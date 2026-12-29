#nullable enable
using System;
using System.Threading;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Fargo;

/// <summary>
/// Zero-allocation telemetry counters for live Android diagnostics across Fargo's Souls v2.0.
/// </summary>
internal sealed class FargoMicroProfiler
{
    private long trailsDirect;
    private long idleRtSkipped;
    private long prtBlocked;
    private long prtPoolFixed;
    private long prtDirectDrawn;
    private long mbIdleSkipped;
    private long mbSpawnCapped;
    private long planteraFixed;
    private long cutTilesSkipped;
    private long bossScanSkipped;
    private long fxRtSkipped;
    private long glowReduced;
    private long skySkipped;
    private long filterSuppressed;
    private long dustBlocked;

    internal void RecordTrailDirect() => Interlocked.Increment(ref trailsDirect);
    internal void RecordIdleRtSkipped() => Interlocked.Increment(ref idleRtSkipped);
    internal void RecordPrtBlocked() => Interlocked.Increment(ref prtBlocked);
    internal void RecordPrtPoolFixed() => Interlocked.Increment(ref prtPoolFixed);
    internal void RecordPrtDirectDrawn() => Interlocked.Increment(ref prtDirectDrawn);
    internal void RecordMbIdleSkipped() => Interlocked.Increment(ref mbIdleSkipped);
    internal void RecordMbSpawnCapped() => Interlocked.Increment(ref mbSpawnCapped);
    internal void RecordPlanteraFixed() => Interlocked.Increment(ref planteraFixed);
    internal void RecordCutTilesSkipped() => Interlocked.Increment(ref cutTilesSkipped);
    internal void RecordBossScanSkipped() => Interlocked.Increment(ref bossScanSkipped);
    internal void RecordFxRtSkipped() => Interlocked.Increment(ref fxRtSkipped);
    internal void RecordGlowReduced() => Interlocked.Increment(ref glowReduced);
    internal void RecordSkySkipped() => Interlocked.Increment(ref skySkipped);
    internal void RecordFilterSuppressed() => Interlocked.Increment(ref filterSuppressed);
    internal void RecordDustBlocked() => Interlocked.Increment(ref dustBlocked);

    internal string BuildSummaryAndReset()
    {
        long tr = Interlocked.Exchange(ref trailsDirect, 0);
        long ir = Interlocked.Exchange(ref idleRtSkipped, 0);
        long pb = Interlocked.Exchange(ref prtBlocked, 0);
        long pf = Interlocked.Exchange(ref prtPoolFixed, 0);
        long pd = Interlocked.Exchange(ref prtDirectDrawn, 0);
        long mi = Interlocked.Exchange(ref mbIdleSkipped, 0);
        long mc = Interlocked.Exchange(ref mbSpawnCapped, 0);
        long pl = Interlocked.Exchange(ref planteraFixed, 0);
        long ct = Interlocked.Exchange(ref cutTilesSkipped, 0);
        long bs = Interlocked.Exchange(ref bossScanSkipped, 0);
        long fx = Interlocked.Exchange(ref fxRtSkipped, 0);
        long gl = Interlocked.Exchange(ref glowReduced, 0);
        long sk = Interlocked.Exchange(ref skySkipped, 0);
        long fl = Interlocked.Exchange(ref filterSuppressed, 0);
        long du = Interlocked.Exchange(ref dustBlocked, 0);

        return $"prof(trail={tr}, idleRt={ir}, prt={pb}/{pf}/{pd}, mb={mi}/{mc}/{pl}, cut={ct}, scan={bs}, fxRt={fx}, glow={gl}, sky={sk}, flt={fl}, dust={du})";
    }
}
