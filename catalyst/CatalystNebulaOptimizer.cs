#nullable enable
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Dimensity8300AIO.Shared;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace Dimensity8300AIO.Catalyst;

/// <summary>
/// UO-sourced 100% visually lossless NebulaManager idle skip for CatalystMod:
/// Hooks CatalystMod.Graphics.NebulaManager.DrawToTarget and DrawNebulaLayer using closed
/// static generic delegates (&lt;TSelf&gt;) for strict MonoMod v25.4 compliance. Eliminates
/// 4 full-screen RenderTarget swaps, 3 full-screen Clears, 3 full-screen shaders
/// (GreenScreen + 4-texture NebulaSky), and 2 SpriteBatch breaks EVERY frame whenever
/// NebParticles, NebMaskedSprites, Player foamParticleList1, and NebulaSpear/NovaBeam
/// projectiles are all empty. 100% AOT-safe (preferInterpretation: true).
/// Automatically yields completely if UltraOptimizer is installed alongside.
/// </summary>
internal sealed class CatalystNebulaOptimizer
{
    private const BindingFlags InstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static CatalystNebulaOptimizer? activeInstance;

    private readonly List<IDisposable> hooks = new();

    private Func<object, object?>? getNebulaLayer;
    private Func<object, int>? getNebParticlesCount;
    private Func<object, int>? getNebMaskedSpritesCount;
    private Func<Player, int>? getPlayerFoamCount;
    private int nebulaSpearProjType = -1;
    private int novaBeamProjType = -1;

    private uint lastScanTick = uint.MaxValue;
    private bool anyPlayerOrProjFoam;
    private bool nebulaActiveThisFrame = true;
    private volatile bool active;

    internal bool Hooked => hooks.Count == 2;
    internal int HookCount => hooks.Count;
    internal int IdleFramesSkipped { get; private set; }

    internal void Install(Mod? catMod, Assembly catAsm, bool enabled, AioCompanion companion)
    {
        if (!enabled || companion.YieldOverlappingToUO)
            return;

        try
        {
            Type? mgrType = catAsm.GetType("CatalystMod.Graphics.NebulaManager", throwOnError: false);
            Type? layerType = catAsm.GetType("CatalystMod.Graphics.NebulaLayer", throwOnError: false);
            Type? ppType = catAsm.GetType("CatalystMod.ParticlePlayer", throwOnError: false);
            if (mgrType is null || layerType is null || ppType is null)
                return;

            PropertyInfo? layerProp = mgrType.GetProperty("NebulaLayer", InstanceFlags);
            PropertyInfo? nebPartProp = layerType.GetProperty("NebParticles", InstanceFlags);
            PropertyInfo? nebMaskProp = layerType.GetProperty("NebMaskedSprites", InstanceFlags);
            FieldInfo? foamField = ppType.GetField("foamParticleList1", InstanceFlags);

            MethodInfo? drawToTarget = mgrType.GetMethod(
                "DrawToTarget",
                InstanceFlags | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch), typeof(GraphicsDevice) },
                null);
            MethodInfo? drawLayer = mgrType.GetMethod(
                "DrawNebulaLayer",
                InstanceFlags | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(SpriteBatch) },
                null);

            if (layerProp is null || nebPartProp is null || nebMaskProp is null ||
                foamField is null || drawToTarget is null || drawLayer is null)
            {
                return;
            }

            MethodInfo? getModPlayerGeneric = typeof(Player).GetMethod(
                "GetModPlayer", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            PropertyInfo? foamCountProp = foamField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (getModPlayerGeneric is null || foamCountProp is null)
                return;

            MethodInfo getParticlePlayer = getModPlayerGeneric.MakeGenericMethod(ppType);
            ParameterExpression playerParam = Expression.Parameter(typeof(Player), "p");
            ParameterExpression ppVar = Expression.Variable(ppType, "pp");
            ParameterExpression listVar = Expression.Variable(foamField.FieldType, "list");
            Expression foamBody = Expression.Block(
                new[] { ppVar, listVar },
                Expression.Assign(ppVar, Expression.Call(playerParam, getParticlePlayer)),
                Expression.Condition(
                    Expression.ReferenceEqual(ppVar, Expression.Constant(null, ppType)),
                    Expression.Constant(0),
                    Expression.Block(
                        Expression.Assign(listVar, Expression.Field(ppVar, foamField)),
                        Expression.Condition(
                            Expression.ReferenceEqual(listVar, Expression.Constant(null, foamField.FieldType)),
                            Expression.Constant(0),
                            Expression.Property(listVar, foamCountProp)))));
            getPlayerFoamCount = Expression.Lambda<Func<Player, int>>(foamBody, playerParam).Compile(preferInterpretation: true);

            ParameterExpression mgrParam = Expression.Parameter(typeof(object), "m");
            getNebulaLayer = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Property(Expression.Convert(mgrParam, mgrType), layerProp), typeof(object)),
                mgrParam).Compile(preferInterpretation: true);

            getNebParticlesCount = CompileInstanceCollectionCountGetter(layerType, nebPartProp);
            getNebMaskedSpritesCount = CompileInstanceCollectionCountGetter(layerType, nebMaskProp);
            if (getNebParticlesCount is null || getNebMaskedSpritesCount is null)
                return;

            if (catMod is not null)
            {
                try
                {
                    if (catMod.TryFind<ModProjectile>("NebulaSpear", out ModProjectile? spear) && spear is not null)
                        nebulaSpearProjType = spear.Type;
                    if (catMod.TryFind<ModProjectile>("NovaBeam", out ModProjectile? beam) && beam is not null)
                        novaBeamProjType = beam.Type;
                }
                catch { }
            }

            activeInstance = this;
            active = true;

            MethodInfo closedDraw = typeof(CatalystNebulaOptimizer)
                .GetMethod(nameof(OnNebulaDrawToTarget), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(mgrType);
            Type origDrawType = typeof(Action<,,>).MakeGenericType(mgrType, typeof(SpriteBatch), typeof(GraphicsDevice));
            Type hookDrawType = typeof(Action<,,,>).MakeGenericType(origDrawType, mgrType, typeof(SpriteBatch), typeof(GraphicsDevice));
            hooks.Add(RuntimeHookHelper.Create(drawToTarget, Delegate.CreateDelegate(hookDrawType, closedDraw)));

            MethodInfo closedLayer = typeof(CatalystNebulaOptimizer)
                .GetMethod(nameof(OnNebulaDrawLayer), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(mgrType);
            Type origLayerType = typeof(Action<,>).MakeGenericType(mgrType, typeof(SpriteBatch));
            Type hookLayerType = typeof(Action<,,>).MakeGenericType(origLayerType, mgrType, typeof(SpriteBatch));
            hooks.Add(RuntimeHookHelper.Create(drawLayer, Delegate.CreateDelegate(hookLayerType, closedLayer)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[D8300-AIO:catalyst] NebulaManager idle skip skipped: {ex.Message}");
            Dispose();
        }
    }

    private static Func<object, int>? CompileInstanceCollectionCountGetter(Type ownerType, PropertyInfo prop)
    {
        PropertyInfo? countProp = prop.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
        if (countProp is null || countProp.PropertyType != typeof(int))
            return null;

        ParameterExpression p = Expression.Parameter(typeof(object), "o");
        ParameterExpression listVar = Expression.Variable(prop.PropertyType, "c");
        Expression body = Expression.Block(
            new[] { listVar },
            Expression.Assign(listVar, Expression.Property(Expression.Convert(p, ownerType), prop)),
            Expression.Condition(
                Expression.ReferenceEqual(listVar, Expression.Constant(null, prop.PropertyType)),
                Expression.Constant(0),
                Expression.Property(listVar, countProp)));
        return Expression.Lambda<Func<object, int>>(body, p).Compile(preferInterpretation: true);
    }

    private bool HasAnyPlayerOrProjFoam()
    {
        uint tick = Main.GameUpdateCount;
        if (tick == lastScanTick)
            return anyPlayerOrProjFoam;

        lastScanTick = tick;
        bool found = false;

        if (nebulaSpearProjType >= 0 || novaBeamProjType >= 0)
        {
            Projectile[]? projs = Main.projectile;
            if (projs is not null)
            {
                int lim = Math.Min(Main.maxProjectiles, projs.Length);
                for (int i = 0; i < lim; i++)
                {
                    Projectile? pr = projs[i];
                    if (pr is not null && pr.active && (pr.type == nebulaSpearProjType || pr.type == novaBeamProjType))
                    {
                        found = true;
                        break;
                    }
                }
            }
        }

        if (!found && getPlayerFoamCount is not null)
        {
            Player[]? players = Main.player;
            if (players is not null)
            {
                int lim = Math.Min(Main.maxPlayers, players.Length);
                for (int i = 0; i < lim; i++)
                {
                    Player? pl = players[i];
                    if (pl is not null && pl.active && getPlayerFoamCount(pl) > 0)
                    {
                        found = true;
                        break;
                    }
                }
            }
        }

        anyPlayerOrProjFoam = found;
        return found;
    }

    private static void OnNebulaDrawToTarget<TSelf>(
        Action<TSelf, SpriteBatch, GraphicsDevice> orig,
        TSelf self,
        SpriteBatch sb,
        GraphicsDevice gd)
        where TSelf : class
    {
        CatalystNebulaOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && self is not null &&
            opt.getNebulaLayer is not null && opt.getNebParticlesCount is not null && opt.getNebMaskedSpritesCount is not null)
        {
            object? layer = opt.getNebulaLayer(self);
            bool hasContent = layer is not null &&
                (opt.getNebParticlesCount(layer) > 0 ||
                 opt.getNebMaskedSpritesCount(layer) > 0 ||
                 opt.HasAnyPlayerOrProjFoam());

            opt.nebulaActiveThisFrame = hasContent;
            if (!hasContent)
            {
                opt.IdleFramesSkipped++;
                return;
            }
        }
        else if (opt is not null)
        {
            opt.nebulaActiveThisFrame = true;
        }

        orig(self!, sb, gd);
    }

    private static void OnNebulaDrawLayer<TSelf>(
        Action<TSelf, SpriteBatch> orig,
        TSelf self,
        SpriteBatch sb)
        where TSelf : class
    {
        CatalystNebulaOptimizer? opt = activeInstance;
        if (opt is not null && opt.active && !Main.gameMenu && !opt.nebulaActiveThisFrame)
            return;

        orig(self, sb);
    }

    internal void Dispose()
    {
        active = false;
        if (ReferenceEquals(activeInstance, this))
            activeInstance = null;

        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try { hooks[i].Dispose(); } catch { }
        }
        hooks.Clear();

        getNebulaLayer = null;
        getNebParticlesCount = null;
        getNebMaskedSpritesCount = null;
        getPlayerFoamCount = null;
        nebulaSpearProjType = -1;
        novaBeamProjType = -1;
        lastScanTick = uint.MaxValue;
        anyPlayerOrProjFoam = false;
        nebulaActiveThisFrame = true;
    }
}
