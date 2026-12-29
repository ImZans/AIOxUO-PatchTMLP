#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace Dimensity8300AIO.Shared;

internal enum AioPatchHealthState
{
    Active,
    Yielded,
    AutoDisabled,
    RuntimeTripped
}

/// <summary>
/// Lightweight fail-safe patch health registry modeled on UltraOptimizer v5.1.1.0 PatchHealthRegistry.
/// Tracks each sub-patch as Active, Yielded (clean companion hand-off), AutoDisabled (signature/mod
/// update safety fallback), or RuntimeTripped (circuit breaker). Zero per-frame allocations.
/// </summary>
internal sealed class AioPatchHealth
{
    private struct Entry
    {
        public string Id;
        public AioPatchHealthState State;
        public int HookCount;
        public string Detail;
    }

    private readonly List<Entry> entries = new(16);
    private readonly Dictionary<string, int> indexById = new(StringComparer.OrdinalIgnoreCase);

    internal int ActiveCount { get; private set; }
    internal int YieldedCount { get; private set; }
    internal int AutoDisabledCount { get; private set; }
    internal int RuntimeTrippedCount { get; private set; }

    internal void RecordActive(string patchId, int hookCount, string? detail = null)
    {
        Upsert(patchId, AioPatchHealthState.Active, Math.Max(0, hookCount), detail ?? string.Empty);
    }

    internal void RecordYielded(string patchId, string reason)
    {
        Upsert(patchId, AioPatchHealthState.Yielded, 0, reason ?? string.Empty);
    }

    internal void RecordAutoDisabled(string patchId, string reason)
    {
        Upsert(patchId, AioPatchHealthState.AutoDisabled, 0, reason ?? string.Empty);
    }

    internal void RecordRuntimeTrip(string patchId, string reason)
    {
        Upsert(patchId, AioPatchHealthState.RuntimeTripped, 0, reason ?? string.Empty);
    }

    private void Upsert(string patchId, AioPatchHealthState state, int hookCount, string detail)
    {
        if (string.IsNullOrEmpty(patchId))
            return;

        Entry entry = new()
        {
            Id = patchId,
            State = state,
            HookCount = hookCount,
            Detail = detail
        };

        if (indexById.TryGetValue(patchId, out int idx) && (uint)idx < (uint)entries.Count)
        {
            entries[idx] = entry;
        }
        else
        {
            indexById[patchId] = entries.Count;
            entries.Add(entry);
        }

        Recount();
    }

    private void Recount()
    {
        int a = 0, y = 0, d = 0, t = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            switch (entries[i].State)
            {
                case AioPatchHealthState.Active: a++; break;
                case AioPatchHealthState.Yielded: y++; break;
                case AioPatchHealthState.AutoDisabled: d++; break;
                case AioPatchHealthState.RuntimeTripped: t++; break;
            }
        }
        ActiveCount = a;
        YieldedCount = y;
        AutoDisabledCount = d;
        RuntimeTrippedCount = t;
    }

    internal string BuildSummary()
    {
        if (entries.Count == 0)
            return "health=[empty]";

        var sb = new StringBuilder(192);
        sb.Append($"health=[ON={ActiveCount},YIELD={YieldedCount},OFF={AutoDisabledCount},TRIP={RuntimeTrippedCount}: ");
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");

            Entry e = entries[i];
            string tag = e.State switch
            {
                AioPatchHealthState.Active => e.HookCount > 0 ? $"ON({e.HookCount}h)" : "ON",
                AioPatchHealthState.Yielded => string.IsNullOrEmpty(e.Detail) ? "YIELD" : $"YIELD({e.Detail})",
                AioPatchHealthState.AutoDisabled => string.IsNullOrEmpty(e.Detail) ? "OFF" : $"OFF({e.Detail})",
                AioPatchHealthState.RuntimeTripped => string.IsNullOrEmpty(e.Detail) ? "TRIP" : $"TRIP({e.Detail})",
                _ => "?"
            };
            sb.Append(e.Id).Append('=').Append(tag);
        }
        sb.Append(']');
        return sb.ToString();
    }

    internal void Reset()
    {
        entries.Clear();
        indexById.Clear();
        ActiveCount = 0;
        YieldedCount = 0;
        AutoDisabledCount = 0;
        RuntimeTrippedCount = 0;
    }
}
