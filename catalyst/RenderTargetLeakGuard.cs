#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Terraria.ModLoader;

using Dimensity8300AIO.Shared;

namespace Dimensity8300AIO.Catalyst;

/// <summary>
/// Watches all RenderTarget2D fields owned by CatalystMod (both static fields and ModSystem
/// instance fields). When Android Render Scale or zoom changes cause CatalystMod to replace a
/// RenderTarget2D without disposing the previous one, this guard safely disposes the orphaned
/// native texture after a 4-frame GPU fence delay — stopping unified LPDDR5X RAM leaks and
/// preventing OOM crashes on Xiaomi 14T.
/// </summary>
internal sealed class RenderTargetLeakGuard
{
    private const BindingFlags AnyStatic =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const BindingFlags AnyInstance =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class WatchedSlot
    {
        public readonly FieldInfo Field;
        public readonly object? Target;
        public readonly string Label;
        public RenderTarget2D? LastSeen;
        public int Replacements;

        public WatchedSlot(FieldInfo field, object? target, string label, RenderTarget2D? initial)
        {
            Field = field;
            Target = target;
            Label = label;
            LastSeen = initial;
        }
    }

    private sealed class PendingDispose
    {
        public readonly RenderTarget2D Target;
        public int DelayTicks;

        public PendingDispose(RenderTarget2D target, int delayTicks)
        {
            Target = target;
            DelayTicks = delayTicks;
        }
    }

    private readonly List<WatchedSlot> watched = new();
    private readonly List<PendingDispose> pending = new();
    private readonly HashSet<RenderTarget2D> queuedSet = new(ReferenceEqualityComparer.Instance);

    internal int WatchedFieldCount => watched.Count;
    internal int LeakedTargetsDisposed { get; private set; }
    internal string LastThrashingLabel { get; private set; } = "";

    internal void Bind(Assembly? catalystAsm, Mod? catalystMod)
    {
        watched.Clear();
        if (catalystAsm is null)
            return;

        // 1. Scan all static RenderTarget2D fields declared in CatalystMod.
        Type[] types;
        try { types = catalystAsm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = FilterNonNull(ex.Types); }
        catch { return; }

        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t.IsGenericTypeDefinition)
                continue;

            FieldInfo[] fields;
            try { fields = t.GetFields(AnyStatic); }
            catch { continue; }

            for (int j = 0; j < fields.Length; j++)
            {
                FieldInfo f = fields[j];
                if (!typeof(RenderTarget2D).IsAssignableFrom(f.FieldType))
                    continue;

                try
                {
                    RenderTarget2D? current = f.GetValue(null) as RenderTarget2D;
                    watched.Add(new WatchedSlot(f, null, $"{t.Name}.{f.Name}", current));
                }
                catch { }
            }
        }

        // 2. Scan instance RenderTarget2D fields on CatalystMod's loaded ModSystem instances.
        if (catalystMod is not null)
        {
            try
            {
                foreach (ILoadable loadable in catalystMod.GetContent())
                {
                    if (loadable is not ModSystem sys)
                        continue;

                    Type st = sys.GetType();
                    FieldInfo[] fields = st.GetFields(AnyInstance);
                    for (int j = 0; j < fields.Length; j++)
                    {
                        FieldInfo f = fields[j];
                        if (!typeof(RenderTarget2D).IsAssignableFrom(f.FieldType))
                            continue;

                        try
                        {
                            RenderTarget2D? current = f.GetValue(sys) as RenderTarget2D;
                            watched.Add(new WatchedSlot(f, sys, $"{st.Name}.{f.Name}", current));
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO:catalyst] ModSystem RT scan skipped: {ex.Message}");
            }
        }
    }

    internal void Step(bool logStatus)
    {
        DrainPendingDisposals();

        if (watched.Count == 0)
            return;

        for (int i = 0; i < watched.Count; i++)
        {
            WatchedSlot slot = watched[i];
            RenderTarget2D? current;
            try
            {
                current = slot.Field.GetValue(slot.Target) as RenderTarget2D;
            }
            catch
            {
                continue;
            }

            if (ReferenceEquals(current, slot.LastSeen))
                continue;

            RenderTarget2D? previous = slot.LastSeen;
            slot.LastSeen = current;

            if (previous is not null && !previous.IsDisposed && !IsReferencedElsewhere(previous))
            {
                if (queuedSet.Add(previous))
                {
                    // Wait 4 ticks so Mali-G615 completes any queued command buffers referencing it.
                    pending.Add(new PendingDispose(previous, 4));
                    slot.Replacements++;
                    if (slot.Replacements == 3 && logStatus)
                    {
                        LastThrashingLabel = slot.Label;
                        Console.WriteLine(
                            $"[D8300-AIO:catalyst] RenderTarget leak guard triggered on {slot.Label} " +
                            "(disposing orphaned targets safely).");
                    }
                }
            }
        }
    }

    private bool IsReferencedElsewhere(RenderTarget2D target)
    {
        for (int i = 0; i < watched.Count; i++)
        {
            if (ReferenceEquals(watched[i].LastSeen, target))
                return true;
        }
        return false;
    }

    private void DrainPendingDisposals()
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            PendingDispose item = pending[i];
            item.DelayTicks--;
            if (item.DelayTicks > 0)
                continue;

            pending.RemoveAt(i);
            queuedSet.Remove(item.Target);

            if (!item.Target.IsDisposed && !IsReferencedElsewhere(item.Target))
            {
                try
                {
                    item.Target.Dispose();
                    LeakedTargetsDisposed++;
                }
                catch { }
            }
        }
    }

    internal void Dispose()
    {
        for (int i = 0; i < pending.Count; i++)
        {
            RenderTarget2D rt = pending[i].Target;
            if (!rt.IsDisposed)
            {
                try { rt.Dispose(); }
                catch { }
            }
        }
        pending.Clear();
        queuedSet.Clear();
        watched.Clear();
    }

    private static Type[] FilterNonNull(Type?[] raw)
    {
        var list = new List<Type>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] is not null)
                list.Add(raw[i]!);
        }
        return list.ToArray();
    }
}
