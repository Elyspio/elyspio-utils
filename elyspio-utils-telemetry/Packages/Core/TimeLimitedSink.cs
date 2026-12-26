using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;

namespace Elyspio.Utils.Telemetry;

/// <summary>
///     Limits the last flush of a sink: Serilog waits for its batches without a limit, so a collector that accepts the
///     connection and never answers would hold the process until it is killed. The SDK already limits the traces and the
///     metrics to 5 s each.
/// </summary>
internal sealed class TimeLimitedSink(ILogEventSink sink) : ILogEventSink, IDisposable
{
	/// <summary>With the 10 s of the traces and the metrics, the stop stays under 15 s.</summary>
	private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

	public void Emit(LogEvent logEvent) => sink.Emit(logEvent);

	public void Dispose()
	{
		// On its own background thread: it does not wait for a busy thread pool, and once abandoned it does not keep the process alive.
		var flush = Task.Factory.StartNew(() => (sink as IDisposable)?.Dispose(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		if (!flush.Wait(Limit)) SelfLog.WriteLine("Last logs not exported after {0}", Limit);
	}
}
