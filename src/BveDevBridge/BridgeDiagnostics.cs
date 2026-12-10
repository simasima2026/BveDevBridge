using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace BveDevBridge;

internal sealed class BridgeDiagnostics : IDisposable
{
	internal enum Event
	{
		EnsureTimer,
		TimerStarted,
		TimerTick,
		Poll,
		Tick,
		Draw,
		ScenarioCreated,
		ScenarioClosed,
		UdpReceived,
		UdpPing,
		Dispatch,
		Expired,
		PausedRedraw
	}

	private sealed class Counter
	{
		public long Count;

		public long LastUtc;

		public int Thread;

		public long OtherThreadCalls;
	}

	private readonly Counter[] counters;

	private readonly string path;

	private readonly Timer reporter;

	private readonly int pid = Process.GetCurrentProcess().Id;

	private long previousSample = Stopwatch.GetTimestamp();

	private int reporting;

	private BridgeDiagnostics(string path)
	{
		this.path = path;
		counters = new Counter[Enum.GetValues(typeof(Event)).Length];
		for (int i = 0; i < counters.Length; i++)
		{
			counters[i] = new Counter();
		}
		reporter = new Timer(Report, null, 1000, 1000);
	}

	public static BridgeDiagnostics Open()
	{
		string environmentVariable = Environment.GetEnvironmentVariable("BVE_DEV_BRIDGE_TRACE");
		if (!string.IsNullOrWhiteSpace(environmentVariable) && Path.IsPathRooted(environmentVariable))
		{
			return new BridgeDiagnostics(environmentVariable);
		}
		return null;
	}

	public void Record(Event name)
	{
		Counter counter = counters[(int)name];
		int managedThreadId = Thread.CurrentThread.ManagedThreadId;
		int num = Interlocked.CompareExchange(ref counter.Thread, managedThreadId, 0);
		if (num != 0 && num != managedThreadId)
		{
			Interlocked.Increment(ref counter.OtherThreadCalls);
		}
		Interlocked.Exchange(ref counter.LastUtc, DateTime.UtcNow.Ticks);
		Interlocked.Increment(ref counter.Count);
	}

	private void Report(object state)
	{
		if (Interlocked.Exchange(ref reporting, 1) != 0)
		{
			return;
		}
		try
		{
			StringBuilder stringBuilder = new StringBuilder();
			long timestamp = Stopwatch.GetTimestamp();
			double num = (double)(timestamp - previousSample) / (double)Stopwatch.Frequency;
			previousSample = timestamp;
			stringBuilder.AppendFormat(CultureInfo.InvariantCulture, "{0:O} pid={1} interval_s={2:F3}", DateTime.UtcNow, pid, num);
			for (int i = 0; i < counters.Length; i++)
			{
				Counter counter = counters[i];
				long num2 = Interlocked.Exchange(ref counter.Count, 0L);
				long num3 = Interlocked.Read(ref counter.LastUtc);
				stringBuilder.AppendFormat(CultureInfo.InvariantCulture, " {0}={1}@{2}", (Event)i, num2, Volatile.Read(ref counter.Thread));
				if (num3 != 0L)
				{
					stringBuilder.AppendFormat(CultureInfo.InvariantCulture, "/{0:HH:mm:ss.fff}", new DateTime(num3, DateTimeKind.Utc));
				}
				long num4 = Interlocked.Exchange(ref counter.OtherThreadCalls, 0L);
				if (num4 > 0)
				{
					stringBuilder.AppendFormat(CultureInfo.InvariantCulture, "+{0}other", num4);
				}
			}
			File.AppendAllText(path, stringBuilder.AppendLine().ToString());
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
		finally
		{
			Volatile.Write(ref reporting, 0);
		}
	}

	public void Dispose()
	{
		reporter.Dispose();
	}
}
