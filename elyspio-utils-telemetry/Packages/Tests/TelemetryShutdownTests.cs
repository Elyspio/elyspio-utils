using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Shouldly;
using Xunit;

namespace Elyspio.Utils.Telemetry.Tests;

/// <summary>Durations are measured: these tests do not share the processor with the others.</summary>
[CollectionDefinition(nameof(TelemetryShutdownTests), DisableParallelization = true)]
public sealed class TelemetryShutdownCollection;

[Collection(nameof(TelemetryShutdownTests))]
public sealed class TelemetryShutdownTests
{
	private const string Grpc = "grpc";
	private const string Http = "http/protobuf";
	private const string MeterName = "Elyspio.Tests.Shutdown";

	/// <summary>5 s for the metrics, 5 s for the traces, 3 s for the logs, and a margin for a slow machine.</summary>
	private static readonly TimeSpan Limit = TimeSpan.FromSeconds(16);

	[Theory]
	[InlineData(Grpc)]
	[InlineData(Http)]
	public async Task The_last_log_span_and_metric_reach_a_collector_that_answers(string protocol)
	{
		await using var collector = await Collector.Start(protocol, answers: true);

		await RunAndDispose(collector.Endpoint, protocol);

		collector.Received.ShouldBe(["last-log", "last-metric", "last-span"], ignoreOrder: true);
	}

	[Theory]
	[InlineData(Grpc)]
	[InlineData(Http)]
	public async Task A_silent_collector_does_not_hold_the_shutdown(string protocol)
	{
		await using var collector = await Collector.Start(protocol, answers: false);

		(await RunAndDispose(collector.Endpoint, protocol)).ShouldBeLessThan(Limit);
	}

	[Fact]
	public async Task Telemetry_written_while_a_hosted_service_is_disposed_is_exported()
	{
		await using var collector = await Collector.Start(Http, answers: true);

		await RunAndDispose(collector.Endpoint, Http, services => services.AddHostedService<WritesOnDispose>());

		collector.Received.ShouldBe(["last-log", "last-metric", "last-span", "late-log", "late-metric", "late-span"], ignoreOrder: true);
	}

	/// <summary>Runs an application that writes one log, span and metric just before it stops. Returns the duration of the stop.</summary>
	private static async Task<TimeSpan> RunAndDispose(string endpoint, string protocol, Action<IServiceCollection>? configureFirst = null)
	{
		using var source = new ActivitySource("Elyspio.Tests.Shutdown");
		using var meter = new Meter(MeterName);

		var builder = WebApplication.CreateBuilder();
		builder.WebHost.UseTestServer();
		builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
		builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocol;
		configureFirst?.Invoke(builder.Services);
		builder.AddElyspioTelemetry(options => options.Metrics = metrics => metrics.AddMeter(MeterName));

		var app = builder.Build();
		await app.StartAsync(TestContext.Current.CancellationToken);

		using (source.StartActivity("last-span")) app.Logger.LogInformation("last-log");
		meter.CreateCounter<int>("last-metric").Add(1);

		var started = Stopwatch.GetTimestamp();
		await app.StopAsync(TestContext.Current.CancellationToken);
		await app.DisposeAsync();
		var elapsed = Stopwatch.GetElapsedTime(started);

		// A service disposed after the logger may still write, even when the last flush was abandoned.
		Should.NotThrow(() => app.Logger.LogInformation("after the logger"));
		return elapsed;
	}

	/// <summary>Registered before the telemetry and depending on its providers: disposed just before them.</summary>
	private sealed class WritesOnDispose(TracerProvider traces, MeterProvider metrics, ILogger<WritesOnDispose> logger) : IHostedService, IDisposable
	{
		private readonly ActivitySource _source = new("Elyspio.Tests.Shutdown.Late");
		private readonly Meter _meter = new(MeterName);

		public Task StartAsync(CancellationToken cancellationToken)
		{
			traces.ShouldNotBeNull();
			metrics.ShouldNotBeNull();
			return Task.CompletedTask;
		}

		public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public void Dispose()
		{
			using (_source.StartActivity("late-span")) logger.LogInformation("late-log");
			_meter.CreateCounter<int>("late-metric").Add(1);
		}
	}

	/// <summary>OTLP collector on a free port: records which of the expected items it reads, then answers or stays silent.</summary>
	private sealed class Collector(WebApplication app, ConcurrentDictionary<string, bool> received) : IAsyncDisposable
	{
		/// <summary>A silent collector drops its requests after the limit: a stop without a limit fails the test instead of blocking it.</summary>
		private static readonly TimeSpan ReleaseAfter = TimeSpan.FromSeconds(25);

		private static readonly string[] Expected = ["last-log", "last-metric", "last-span", "late-log", "late-metric", "late-span"];

		public string Endpoint => app.Urls.Single();

		public IEnumerable<string> Received => received.Keys;

		public static async Task<Collector> Start(string protocol, bool answers)
		{
			var received = new ConcurrentDictionary<string, bool>();
			var builder = WebApplication.CreateSlimBuilder();
			builder.Logging.ClearProviders();
			builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0,
				listen => listen.Protocols = protocol == Grpc ? HttpProtocols.Http2 : HttpProtocols.Http1));

			var app = builder.Build();
			app.Run(async context =>
			{
				using var body = new MemoryStream();
				await context.Request.Body.CopyToAsync(body, context.RequestAborted);
				if (!answers)
				{
					await Task.Delay(ReleaseAfter, context.RequestAborted);
					context.Abort();
					return;
				}

				var content = Encoding.Latin1.GetString(body.ToArray());
				foreach (var item in Expected.Where(content.Contains)) received[item] = true;

				if (protocol != Grpc) return;
				context.Response.ContentType = "application/grpc";
				await context.Response.Body.WriteAsync(new byte[5], context.RequestAborted); // empty message
				context.Response.AppendTrailer("grpc-status", "0");
			});

			await app.StartAsync(TestContext.Current.CancellationToken);
			return new Collector(app, received);
		}

		public async ValueTask DisposeAsync()
		{
			// Do not wait for the requests left without an answer.
			await app.StopAsync(new CancellationToken(true));
			await app.DisposeAsync();
		}
	}
}
