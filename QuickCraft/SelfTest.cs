using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace QuickCraft;

/// <summary>
/// <c>/quickcraft selftest</c>: real vanilla recipes through the whole quick craft path (wheel options, repeat counts,
/// the server's request handler and vanilla's grid), with a stand-in player whose hotbar and backpack are plain
/// inventories. Covers a plain craft, a tool (wear, kept in hand), a liquid from a bucket, both hands, and an
/// inventory that changed under a plan (nothing lost).
/// </summary>
public static class SelfTest
{
    public static TextCommandResult Run(ICoreServerAPI api, ILogger log)
    {
        int checks = 0, fails = 0;
        void Check(bool ok, string what)
        {
            checks++;
            if (!ok) fails++;
            log.Notification("[selftest] {0} {1}", ok ? "PASS" : "FAIL", what);
        }

        foreach (var (name, test) in new (string, Action<ICoreServerAPI, Action<bool, string>>)[]
                 { ("plain", Plain), ("tool", Tool), ("liquid", Liquid), ("hands", BothHands), ("changed", Changed), ("index", Index) })
        {
            try { test(api, Check); }
            catch (Exception e) { Check(false, $"{name}: threw {e}"); }
        }
        string summary = fails == 0 ? $"Selftest passed ({checks} checks)" : $"Selftest FAILED ({fails} of {checks} checks)";
        log.Notification("[selftest] {0}", summary);
        return fails == 0 ? TextCommandResult.Success(summary) : TextCommandResult.Error(summary);
    }

    private static CollectibleObject Get(ICoreServerAPI api, string code)
    {
        var loc = new AssetLocation(code);
        return (CollectibleObject?)api.World.GetItem(loc) ?? api.World.GetBlock(loc) ?? throw new Exception($"no {code} loaded");
    }

    private static CraftRequest Request(WheelOption o, PinMode mode, int times) => new()
    {
        RecipeIndex = o.RecipeIndex,
        OutputCode = CraftExecutor.OutputCode(o.Plan.Recipe),
        Times = times,
        PinMain = mode is PinMode.Main or PinMode.Both,
        PinOffhand = mode is PinMode.Offhand or PinMode.Both,
        IncludeBackpack = true,
    };

    private static string Names(List<WheelOption> opts) => string.Join(", ", opts.Take(12).Select(o => o.Name)) + (opts.Count > 12 ? ", ..." : "");

    private static int Given(TestPlayer p, CollectibleObject c) => p.Given.Where(s => s.Collectible == c).Sum(s => s.StackSize);

    /// <summary>Dry grass in hand, sticks in the backpack: a firestarter, twice, then no more.</summary>
    private static void Plain(ICoreServerAPI api, Action<bool, string> check)
    {
        var grass = Get(api, "game:drygrass");
        var stick = Get(api, "game:stick");
        var fs = Get(api, "game:firestarter");
        var p = new TestPlayer(api);
        p.Hand.Itemstack = new ItemStack(grass, 3);
        p.Backpack[2].Itemstack = new ItemStack(stick, 5);

        var opts = WheelOptions.Build(p.Player, new QuickCraftConfig(), out var mode, out var sources);
        var opt = opts.FirstOrDefault(o => o.Output.Collectible == fs);
        check(opt != null && mode == PinMode.Main, $"plain: dry grass in hand offers a firestarter (mode {mode}; {opts.Count}: {Names(opts)})");
        if (opt == null) return;
        int reps = Planner.CountRepeats(p.Player, opt.Plan.Recipe, sources, 99);
        check(reps == 2, $"plain: 3 grass and 5 sticks make 2 firestarters (counted {reps})");
        check(opt.Inputs.Count == 2 && opt.Inputs.Any(i => i.stack.Collectible == stick && i.stack.StackSize == 2 && !i.tool),
            "plain: the wheel lists 1 grass and 2 sticks: " + string.Join(", ", opt.Inputs.Select(i => $"{i.stack.StackSize}x {i.stack.GetName()}")));

        int made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 1), out var err);
        check(made == 1 && p.Hand.StackSize == 2 && p.Backpack[2].StackSize == 3 && Given(p, fs) == 1,
            $"plain: crafted 1 ({made}, '{err}'): grass {p.Hand.StackSize}, sticks {p.Backpack[2].StackSize}, firestarters given {Given(p, fs)}");

        made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 5), out err);
        check(made == 1 && p.Hand.StackSize == 1 && p.Backpack[2].StackSize == 1 && Given(p, fs) == 2,
            $"plain: asked for 5, made what the sticks allow ({made}): grass {p.Hand.StackSize}, sticks {p.Backpack[2].StackSize}");

        made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 1), out err);
        check(made == 0 && err == "quickcraft:err-missing" && p.Hand.StackSize == 1 && p.Backpack[2].StackSize == 1,
            $"plain: with 1 stick left nothing is made and nothing is taken ('{err}')");
    }

    /// <summary>An axe in hand and logs on the hotbar: firewood; the axe stays in hand, a little worn.</summary>
    private static void Tool(ICoreServerAPI api, Action<bool, string> check)
    {
        var axe = Get(api, "game:axe-flint");
        var log = Get(api, "game:log-placed-oak-ud");
        var firewood = Get(api, "game:firewood");
        var p = new TestPlayer(api);
        p.Hand.Itemstack = new ItemStack(axe);
        p.Hotbar[3].Itemstack = new ItemStack(log, 2);
        int dura = axe.GetRemainingDurability(p.Hand.Itemstack);

        var opts = WheelOptions.Build(p.Player, new QuickCraftConfig(), out var mode, out _);
        var opt = opts.FirstOrDefault(o => o.Output.Collectible == firewood);
        check(opt != null && opt.Output.StackSize == 4 && opt.Inputs.Any(i => i.tool && i.stack.Collectible == axe),
            $"tool: an axe in hand offers 4 firewood, the axe as a tool ({opts.Count}: {Names(opts)})");
        if (opt == null) return;

        int made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 1), out var err);
        int after = p.Hand.Itemstack == null ? -1 : axe.GetRemainingDurability(p.Hand.Itemstack);
        check(made == 1 && p.Hand.Itemstack?.Collectible == axe && after == dura - 1 && p.Hotbar[3].StackSize == 1 && Given(p, firewood) == 4,
            $"tool: chopped once ('{err}'): axe in hand at {after}/{dura} durability, logs {p.Hotbar[3].StackSize}, firewood {Given(p, firewood)}");
    }

    /// <summary>Flour in hand, a bucket of 2 L water: dough twice; the bucket stays, emptied.</summary>
    private static void Liquid(ICoreServerAPI api, Action<bool, string> check)
    {
        var flour = Get(api, "game:flour-spelt");
        var dough = Get(api, "game:dough-spelt");
        var water = Get(api, "game:waterportion");
        if (Get(api, "game:woodbucket") is not BlockLiquidContainerBase bucket) { check(false, "liquid: the wooden bucket is a liquid container"); return; }
        var p = new TestPlayer(api);
        p.Hand.Itemstack = new ItemStack(flour, 3);
        var bstack = new ItemStack(bucket);
        float perLitre = BlockLiquidContainerBase.GetContainableProps(new ItemStack(water))?.ItemsPerLitre ?? 100;
        bucket.SetContent(bstack, new ItemStack(water, (int)(2 * perLitre)));
        p.Hotbar[1].Itemstack = bstack;

        var opts = WheelOptions.Build(p.Player, new QuickCraftConfig(), out var mode, out var sources);
        var opt = opts.FirstOrDefault(o => o.Output.Collectible == dough);
        check(opt != null, $"liquid: flour with a bucket of water offers dough ({opts.Count}: {Names(opts)})");
        if (opt == null) return;
        int reps = Planner.CountRepeats(p.Player, opt.Plan.Recipe, sources, 99);
        check(reps == 2, $"liquid: 2 L of water and 3 flour make 2 dough (counted {reps})");

        int made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 10), out var err);
        float left = p.Hotbar[1].Itemstack?.Collectible is BlockLiquidContainerBase b ? b.GetCurrentLitres(p.Hotbar[1].Itemstack) : -1;
        check(made == 2 && p.Hotbar[1].Itemstack?.Collectible == bucket && left < 0.01f && p.Hand.StackSize == 1 && Given(p, dough) == 2,
            $"liquid: asked for 10, made {made} ('{err}'): bucket kept with {left:0.##} L, flour {p.Hand.StackSize}, dough {Given(p, dough)}");
    }

    /// <summary>Grass in hand, sticks in the offhand: the wheel narrows to recipes using both; an unrelated offhand doesn't.</summary>
    private static void BothHands(ICoreServerAPI api, Action<bool, string> check)
    {
        var grass = Get(api, "game:drygrass");
        var stick = Get(api, "game:stick");
        var fs = Get(api, "game:firestarter");
        var p = new TestPlayer(api);
        p.Hand.Itemstack = new ItemStack(grass, 1);
        p.Offhand.Itemstack = new ItemStack(stick, 2);

        var opts = WheelOptions.Build(p.Player, new QuickCraftConfig(), out var mode, out _);
        var opt = opts.FirstOrDefault(o => o.Output.Collectible == fs);
        check(mode == PinMode.Both && opt != null, $"hands: grass + sticks in the offhand: mode {mode}, {opts.Count}: {Names(opts)}");
        if (opt != null)
        {
            int made = CraftExecutor.Serve(p.Api, p.Player, Request(opt, mode, 1), out var err);
            check(made == 1 && p.Hand.Empty && p.Offhand.Empty && Given(p, fs) == 1, $"hands: crafted from both hands ('{err}')");
        }

        var q = new TestPlayer(api);
        q.Hand.Itemstack = new ItemStack(grass, 1);
        q.Backpack[0].Itemstack = new ItemStack(stick, 2);
        q.Offhand.Itemstack = new ItemStack(Get(api, "game:woodbucket"));
        opts = WheelOptions.Build(q.Player, new QuickCraftConfig(), out mode, out _);
        check(mode == PinMode.Main && opts.Any(o => o.Output.Collectible == fs),
            $"hands: an offhand bucket that grass can't combine with falls back to the main hand (mode {mode})");
    }

    /// <summary>A plan whose sticks vanished before the craft: refused, and the grass it took is back.</summary>
    private static void Changed(ICoreServerAPI api, Action<bool, string> check)
    {
        var grass = Get(api, "game:drygrass");
        var stick = Get(api, "game:stick");
        var p = new TestPlayer(api);
        var held = new ItemStack(grass, 3);
        p.Hand.Itemstack = held;
        p.Backpack[5].Itemstack = new ItemStack(stick, 2);
        var opts = WheelOptions.Build(p.Player, new QuickCraftConfig(), out _, out var sources);
        var opt = opts.FirstOrDefault(o => o.Output.Collectible == Get(api, "game:firestarter"));
        if (opt == null) { check(false, "changed: a firestarter is offered"); return; }
        var plan = Planner.Make(p.Player, opt.Plan.Recipe, sources, requirePins: true, verify: false)!;
        p.Backpack[5].Itemstack = null;
        bool ok = CraftExecutor.Execute(p.Api, p.Player, plan, out var err);
        check(!ok && err == "quickcraft:err-changed" && p.Hand.Itemstack != null && p.Hand.StackSize == 3 && p.Given.Count == 0,
            $"changed: refused ('{err}'), grass back in hand ({p.Hand.StackSize}), nothing given ({p.Given.Count})");
    }

    /// <summary>Recipe indices round-trip, and a request naming the wrong output is refused.</summary>
    private static void Index(ICoreServerAPI api, Action<bool, string> check)
    {
        var all = api.World.GridRecipes;
        int bad = 0;
        for (int i = 0; i < all.Count; i += Math.Max(1, all.Count / 200))
            if (Planner.IndexOf(api.World, all[i]) != i) bad++;
        check(bad == 0, $"index: recipe positions round-trip ({all.Count} grid recipes, {bad} wrong)");

        var p = new TestPlayer(api);
        p.Hand.Itemstack = new ItemStack(Get(api, "game:drygrass"), 3);
        p.Backpack[0].Itemstack = new ItemStack(Get(api, "game:stick"), 4);
        var opt = WheelOptions.Build(p.Player, new QuickCraftConfig(), out var mode, out _).FirstOrDefault();
        if (opt == null) { check(false, "index: something is offered"); return; }
        var req = Request(opt, mode, 1);
        req.OutputCode = "game:nonsense";
        int made = CraftExecutor.Serve(p.Api, p.Player, req, out var err);
        check(made == 0 && err == "quickcraft:err-recipe" && p.Hand.StackSize == 3, $"index: a mismatched output code is refused ('{err}')");
    }
}

/// <summary>
/// A stand-in player for selftests: hotbar (12 slots, 0 active, 11 the offhand) and backpack are plain inventories,
/// stacks it is given are collected in <see cref="Given"/>, and the world and API it sees forward to the real ones.
/// </summary>
public sealed class TestPlayer
{
    public const string Uid = "quickcraft-selftest";
    public readonly InventoryGeneric Hotbar, Backpack;
    public readonly List<ItemStack> Given = new();
    public IPlayer Player { get; }
    public EntityPlayer Entity { get; }
    public IWorldAccessor World { get; }
    /// <summary>The server API, seen through <see cref="World"/> (the crafting grid finds the player through it).</summary>
    public ICoreServerAPI Api { get; }
    public ItemSlot Hand => Hotbar[0];
    public ItemSlot Offhand => Hotbar[11];

    public TestPlayer(ICoreServerAPI api)
    {
        var real = api.World;
        Hotbar = new InventoryGeneric(12, "hotbar", Uid, api);
        Backpack = new InventoryGeneric(16, "backpack", Uid, api);
        var data = Stub.Make<IWorldPlayerData>(null, ("get_CurrentGameMode", _ => EnumGameMode.Survival), ("get_PlayerUID", _ => Uid));
        var inv = Stub.Make<IPlayerInventoryManager>(null,
            ("get_ActiveHotbarSlot", _ => Hotbar[0]),
            ("get_ActiveHotbarSlotNumber", _ => 0),
            ("GetHotbarInventory", _ => Hotbar),
            ("GetOwnInventory", a => (a?[0] as string) switch { "hotbar" => Hotbar, "backpack" => Backpack, _ => null }),
            ("TryGiveItemstack", a =>
            {
                if (a?[0] is ItemStack s && s.StackSize > 0) { Given.Add(s.Clone()); s.StackSize = 0; }
                return true;
            }));
        Entity = new EntityPlayer();
        IPlayer? player = null;
        World = Stub.Make<IWorldAccessor>(real,
            ("PlayerByUid", a => a?[0] as string == Uid ? player : real.PlayerByUid(a?[0] as string)),
            ("PlaySoundAt", _ => null));
        player = Stub.Make<IPlayer>(null,
            ("get_PlayerUID", _ => Uid), ("get_PlayerName", _ => "quickcraft-selftest"), ("get_Entity", _ => Entity),
            ("get_InventoryManager", _ => inv), ("get_WorldData", _ => data), ("HasPrivilege", _ => true));
        Player = player;
        Entity.World = World;
        Entity.Api = api;
        Entity.WatchedAttributes.SetString("playerUID", Uid);
        Api = Stub.Make<ICoreServerAPI>(api, ("get_World", _ => World));
    }
}

/// <summary>An interface stand-in: named members answer from <c>On</c>, the rest go to <c>Target</c> (or give
/// defaults). From VSHearth's selftests.</summary>
public class Stub : DispatchProxy
{
    public object? Target;
    public readonly Dictionary<string, System.Func<object?[]?, object?>> On = new();

    private static bool seesApi;

    public static T Make<T>(object? target, params (string name, System.Func<object?[]?, object?> f)[] on) where T : class
    {
        // IPlayer has an internal member. DispatchProxy lets its proxies reach a library's internals once it has had to
        // make one for an internal type of that library: make one first, for the API's internal ICuboid.
        if (!seesApi && typeof(T).Assembly == typeof(IPlayer).Assembly)
        {
            seesApi = true;
            var inner = typeof(IPlayer).Assembly.GetType("Vintagestory.API.MathTools.ICuboid`2")?.MakeGenericType(typeof(int), typeof(object));
            var create = typeof(DispatchProxy).GetMethods().First(m => m.Name == nameof(Create) && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2);
            if (inner != null) create.MakeGenericMethod(inner, typeof(Stub)).Invoke(null, null);
        }
        var p = Create<T, Stub>();
        var s = (Stub)(object)p;
        s.Target = target;
        foreach (var (n, f) in on) s.On[n] = f;
        return p;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        if (m == null) return null;
        object? r;
        if (On.TryGetValue(m.Name, out var f)) r = f(args);
        else if (Target != null)
        {
            try { return m.Invoke(Target, args); }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
        else r = null;
        if (r == null && m.ReturnType.IsValueType && m.ReturnType != typeof(void)) r = Activator.CreateInstance(m.ReturnType);
        return r;
    }
}
