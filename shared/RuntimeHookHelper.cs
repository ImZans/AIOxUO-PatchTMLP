#nullable enable
using System;
using System.Reflection;

namespace Dimensity8300AIO.Shared;

/// <summary>
/// Creates MonoMod.RuntimeDetour.Hook instances purely via reflection so Roslyn's
/// external-patch compiler (.NET 10) never binds MonoMod.RuntimeDetour at compile time
/// (avoiding CS1705 when MonoMod.RuntimeDetour targets System.Runtime 11.0).
/// Supports optional DetourConfig priority ordering (e.g. priority 950 sitting cleanly
/// outside MobilePerfSuite's EntityHookDispatchPatch at priority 903) with automatic
/// graceful fallback to standard Hook(MethodBase, Delegate).
/// </summary>
internal static class RuntimeHookHelper
{
    private static bool resolved;
    private static ConstructorInfo? twoArgCtor;
    private static ConstructorInfo? threeArgBoolCtor;
    private static ConstructorInfo? threeArgConfigCtor;
    private static Type? detourConfigType;
    private static ConstructorInfo? detourConfigCtor;
    private static int detourConfigPriorityParamIndex = -1;
    private static string? resolveError;

    internal static bool SupportsPriorityConfig
    {
        get
        {
            EnsureResolved();
            return threeArgConfigCtor is not null && detourConfigCtor is not null;
        }
    }

    internal static IDisposable Create(MethodBase target, Delegate detour)
    {
        EnsureResolved();

        object? hookObj;
        try
        {
            if (twoArgCtor is not null)
                hookObj = twoArgCtor.Invoke(new object[] { target, detour });
            else if (threeArgBoolCtor is not null)
                hookObj = threeArgBoolCtor.Invoke(new object[] { target, detour, true });
            else
                throw new InvalidOperationException(resolveError ?? "MonoMod.RuntimeDetour.Hook constructor not found.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }

        if (hookObj is not IDisposable disposable)
            throw new InvalidOperationException("MonoMod.RuntimeDetour.Hook instance did not implement IDisposable.");

        return disposable;
    }

    /// <summary>
    /// Creates a Hook with a DetourConfig specifying an explicit priority (such as 950).
    /// Falls back transparently to Create(target, detour) if DetourConfig is unavailable.
    /// </summary>
    internal static IDisposable CreateWithPriority(MethodBase target, Delegate detour, string configId, int priority, out bool usedPriorityConfig)
    {
        EnsureResolved();
        usedPriorityConfig = false;

        if (threeArgConfigCtor is not null && detourConfigCtor is not null)
        {
            try
            {
                object? cfg = BuildDetourConfig(configId, priority);
                if (cfg is not null)
                {
                    object? hookObj = threeArgConfigCtor.Invoke(new object[] { target, detour, cfg });
                    if (hookObj is IDisposable disposable)
                    {
                        usedPriorityConfig = true;
                        return disposable;
                    }
                }
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                Console.WriteLine($"[D8300-AIO] DetourConfig priority fallback for {configId}: {ex.InnerException.Message}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[D8300-AIO] DetourConfig priority fallback for {configId}: {ex.Message}");
            }
        }

        return Create(target, detour);
    }

    private static object? BuildDetourConfig(string configId, int priority)
    {
        if (detourConfigCtor is null)
            return null;

        ParameterInfo[] ps = detourConfigCtor.GetParameters();
        object?[] args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            if (i == 0 && ps[i].ParameterType == typeof(string))
            {
                args[i] = configId;
            }
            else if (i == detourConfigPriorityParamIndex)
            {
                args[i] = ps[i].ParameterType == typeof(int?) ? (int?)priority : priority;
            }
            else if (ps[i].HasDefaultValue)
            {
                args[i] = ps[i].DefaultValue;
            }
            else if (ps[i].ParameterType.IsValueType)
            {
                args[i] = Activator.CreateInstance(ps[i].ParameterType);
            }
            else
            {
                args[i] = null;
            }
        }

        return detourConfigCtor.Invoke(args);
    }

    private static void EnsureResolved()
    {
        if (resolved)
            return;

        resolved = true;
        Assembly? mmAsm = FindMonoModAssembly();
        Type? hookType = mmAsm?.GetType("MonoMod.RuntimeDetour.Hook", throwOnError: false)
            ?? Type.GetType("MonoMod.RuntimeDetour.Hook, MonoMod.RuntimeDetour", throwOnError: false);

        if (hookType is null)
        {
            resolveError = "Type MonoMod.RuntimeDetour.Hook could not be located in loaded assemblies.";
            return;
        }

        twoArgCtor = hookType.GetConstructor(new[] { typeof(MethodBase), typeof(Delegate) });
        if (twoArgCtor is null)
            threeArgBoolCtor = hookType.GetConstructor(new[] { typeof(MethodBase), typeof(Delegate), typeof(bool) });

        if (twoArgCtor is null && threeArgBoolCtor is null)
            resolveError = $"No compatible Hook(MethodBase, Delegate[, bool]) constructor found on {hookType.AssemblyQualifiedName}.";

        detourConfigType = hookType.Assembly.GetType("MonoMod.RuntimeDetour.DetourConfig", throwOnError: false);
        if (detourConfigType is not null)
        {
            threeArgConfigCtor = hookType.GetConstructor(new[] { typeof(MethodBase), typeof(Delegate), detourConfigType });
            if (threeArgConfigCtor is not null)
            {
                ConstructorInfo[] ctors = detourConfigType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
                for (int i = 0; i < ctors.Length; i++)
                {
                    ParameterInfo[] ps = ctors[i].GetParameters();
                    if (ps.Length >= 2 && ps[0].ParameterType == typeof(string))
                    {
                        for (int j = 1; j < ps.Length; j++)
                        {
                            if (string.Equals(ps[j].Name, "priority", StringComparison.OrdinalIgnoreCase) &&
                                (ps[j].ParameterType == typeof(int) || ps[j].ParameterType == typeof(int?)))
                            {
                                detourConfigCtor = ctors[i];
                                detourConfigPriorityParamIndex = j;
                                break;
                            }
                        }

                        if (detourConfigCtor is not null)
                            break;
                    }
                }
            }
        }
    }

    private static Assembly? FindMonoModAssembly()
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            string? name = assemblies[i].GetName().Name;
            if (string.Equals(name, "MonoMod.RuntimeDetour", StringComparison.OrdinalIgnoreCase))
                return assemblies[i];
        }

        return null;
    }
}
