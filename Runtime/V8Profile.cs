using System;

namespace Nox.V8.Runtime {
	/// <summary>Instantané de consommation d'un isolate (<see cref="V8Isolate.Profile"/>).</summary>
	public readonly struct V8Profile {
		public V8IsolateState State                { get; }
		/// <summary>V8 tourne sans JIT (obligatoire sur iOS / visionOS). Flag global au processus.</summary>
		public bool           IsJitless            { get; }
		public TimeSpan       Uptime               { get; }
		/// <summary>Temps CPU cumulé du thread de l'isolate.</summary>
		public TimeSpan       CpuTime              { get; }
		/// <summary>Part d'un cœur utilisée sur ~500 ms (100 = un cœur plein).</summary>
		public double         CpuUsagePercent      { get; }
		public long           HeapUsedBytes        { get; }
		public long           HeapTotalBytes       { get; }
		public long           HeapLimitBytes       { get; }
		/// <summary>Mémoire réellement engagée par le tas JS.</summary>
		public long           HeapPhysicalBytes    { get; }
		/// <summary>ArrayBuffers &amp; co (hors tas JS).</summary>
		public long           ExternalMemoryBytes  { get; }
		public long           MallocedBytes        { get; }
		public long           PeakMallocedBytes    { get; }
		public long           NativeContexts       { get; }
		public long           EvalsTotal           { get; }
		public long           EvalsFailed          { get; }
		public long           Timeouts             { get; }
		public TimeSpan       LastEvalTime         { get; }
		public TimeSpan       LastEvalCpuTime      { get; }
		public long           PendingCommands      { get; }

		/// <summary>RAM consommée par l'isolate (tas engagé + mémoire native + externe).</summary>
		public long MemoryBytes => HeapPhysicalBytes + MallocedBytes + ExternalMemoryBytes;

		internal V8Profile(in V8Native.NativeProfile p) {
			State               = (V8IsolateState)p.state;
			IsJitless           = p.jitless != 0;
			Uptime              = TimeSpan.FromMilliseconds(p.uptimeMs);
			CpuTime             = TimeSpan.FromTicks((long)(p.cpuTimeNs / 100UL));
			CpuUsagePercent     = p.cpuUsage;
			HeapUsedBytes       = (long)p.heapUsed;
			HeapTotalBytes      = (long)p.heapTotal;
			HeapLimitBytes      = (long)p.heapLimit;
			HeapPhysicalBytes   = (long)p.heapPhysical;
			ExternalMemoryBytes = (long)p.externalMemory;
			MallocedBytes       = (long)p.malloced;
			PeakMallocedBytes   = (long)p.peakMalloced;
			NativeContexts      = (long)p.nativeContexts;
			EvalsTotal          = (long)p.evalsTotal;
			EvalsFailed         = (long)p.evalsFailed;
			Timeouts            = (long)p.timeouts;
			LastEvalTime        = TimeSpan.FromTicks((long)(p.lastEvalNs / 100UL));
			LastEvalCpuTime     = TimeSpan.FromTicks((long)(p.lastEvalCpuNs / 100UL));
			PendingCommands     = (long)p.pendingCommands;
		}

		public override string ToString()
			=> $"{State} | cpu {CpuTime.TotalMilliseconds:F1} ms ({CpuUsagePercent:F1}%) | " +
			   $"heap {HeapUsedBytes / 1024} / {HeapLimitBytes / 1024 / 1024} KB-MB | mem {MemoryBytes / 1024} KB | " +
			   $"evals {EvalsTotal} (failed {EvalsFailed}, timeouts {Timeouts}) | jitless {IsJitless}";
	}
}
