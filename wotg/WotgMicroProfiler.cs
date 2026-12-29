#nullable enable
using System;
using System.Threading;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Wotg;

/// <summary>
/// Zero-allocation telemetry counters for live Android diagnostics across Luminance
/// and Wrath of the Gods rendering pipelines.
/// </summary>
internal sealed class WotgMicroProfiler
{
    private long pixSkipRt;
    private long pixSkipBlit;
    private long prtBlocked;
    private long mbSkipPrepare;
    private long mbBlocked;
    private long filterSuppressed;
    private long tileTargetSkipped;
    private long fastIndexCached;
    private long fastVertexSkipped;
    private long fastSpawnThinned;
    private long mistSkipped;
    private long distortSkipped;
    private long itemPreSkip;
    private long skySkipped;
    private long dustBlocked;

    internal void RecordPixSkipRt() => Interlocked.Increment(ref pixSkipRt);
    internal void RecordPixSkipBlit() => Interlocked.Increment(ref pixSkipBlit);
    internal void RecordPrtBlocked() => Interlocked.Increment(ref prtBlocked);
    internal void RecordMbSkipPrepare() => Interlocked.Increment(ref mbSkipPrepare);
    internal void RecordMbBlocked() => Interlocked.Increment(ref mbBlocked);
    internal void RecordFilterSuppressed() => Interlocked.Increment(ref filterSuppressed);
    internal void RecordTileTargetSkipped() => Interlocked.Increment(ref tileTargetSkipped);
    internal void RecordFastIndexCached() => Interlocked.Increment(ref fastIndexCached);
    internal void RecordFastVertexSkipped() => Interlocked.Increment(ref fastVertexSkipped);
    internal void RecordFastSpawnThinned() => Interlocked.Increment(ref fastSpawnThinned);
    internal void RecordMistSkipped() => Interlocked.Increment(ref mistSkipped);
    internal void RecordDistortSkipped() => Interlocked.Increment(ref distortSkipped);
    internal void RecordItemPreSkip() => Interlocked.Increment(ref itemPreSkip);
    internal void RecordSkySkipped() => Interlocked.Increment(ref skySkipped);
    internal void RecordDustBlocked() => Interlocked.Increment(ref dustBlocked);

    internal string BuildSummaryAndReset()
    {
        long pRt = Interlocked.Exchange(ref pixSkipRt, 0);
        long pBl = Interlocked.Exchange(ref pixSkipBlit, 0);
        long prt = Interlocked.Exchange(ref prtBlocked, 0);
        long mbS = Interlocked.Exchange(ref mbSkipPrepare, 0);
        long mbB = Interlocked.Exchange(ref mbBlocked, 0);
        long flt = Interlocked.Exchange(ref filterSuppressed, 0);
        long til = Interlocked.Exchange(ref tileTargetSkipped, 0);
        long fIx = Interlocked.Exchange(ref fastIndexCached, 0);
        long fVx = Interlocked.Exchange(ref fastVertexSkipped, 0);
        long fSp = Interlocked.Exchange(ref fastSpawnThinned, 0);
        long mst = Interlocked.Exchange(ref mistSkipped, 0);
        long dst = Interlocked.Exchange(ref distortSkipped, 0);
        long itm = Interlocked.Exchange(ref itemPreSkip, 0);
        long sky = Interlocked.Exchange(ref skySkipped, 0);
        long dus = Interlocked.Exchange(ref dustBlocked, 0);

        return $"prof(pix={pRt}/{pBl}, tile={til}, fast={fIx}/{fVx}/{fSp}, prt={prt}, mb={mbS}/{mbB}, flt={flt}, mist={mst}, dist={dst}, item={itm}, sky={sky}, dust={dus})";
    }
}
