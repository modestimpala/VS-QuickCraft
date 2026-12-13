using System;
using System.Linq;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace QuickCraft;

[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class CraftRequest
{
    /// <summary>Position in the world's grid recipe list.</summary>
    public int RecipeIndex;
    /// <summary>The recipe's output code, so a list that differs between client and server can't craft the wrong thing.</summary>
    public string OutputCode = "";
    public int Times = 1;
    public bool PinMain;
    public bool PinOffhand;
    public bool IncludeBackpack = true;
}

[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class CraftResult
{
    public int Crafted;
    /// <summary>Lang key of why nothing (or less than asked) was made; empty when all went well.</summary>
    public string Error = "";
}

/// <summary>
/// Quick Craft: hold the hotkey (R by default) for a wheel of everything the held item (and offhand item) can be
/// crafted into with what the player carries; pick one with the mouse. The client plans and shows; the server plans
/// again from its own copy of the inventory and crafts through vanilla's grid code.
/// </summary>
public class QuickCraftModSystem : ModSystem
{
    public const string ChannelName = "quickcraft";
    public const string HotKeyCode = "quickcraft";

    private ICoreClientAPI? capi;
    private ICoreServerAPI? sapi;
    private IClientNetworkChannel? clientChannel;
    private IServerNetworkChannel? serverChannel;
    private GuiDialogQuickCraft? dialog;

    public QuickCraftConfig Config { get; private set; } = new();

    public override bool ShouldLoad(EnumAppSide forSide) => true;

    public override void Start(ICoreAPI api)
    {
        api.Network.RegisterChannel(ChannelName)
            .RegisterMessageType<CraftRequest>()
            .RegisterMessageType<CraftResult>();
    }

    // ------------------------------------------------------------------ server

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        serverChannel = api.Network.GetChannel(ChannelName).SetMessageHandler<CraftRequest>(OnCraftRequest);
        api.ChatCommands.Create("quickcraft")
            .WithDescription("Quick Craft admin commands")
            .RequiresPrivilege(Privilege.controlserver)
            .BeginSubCommand("version")
                .WithDescription("Show the loaded Quick Craft version")
                .HandleWith(_ => TextCommandResult.Success($"Quick Craft {Mod.Info.Version}"))
            .EndSubCommand()
            .BeginSubCommand("selftest")
                .WithDescription("Craft vanilla recipes through the quick craft path with a stand-in player")
                .HandleWith(_ => SelfTest.Run(api, Mod.Logger))
            .EndSubCommand();
    }

    private void OnCraftRequest(IServerPlayer player, CraftRequest req)
    {
        if (player.Entity == null || !player.Entity.Alive) return;
        int made = CraftExecutor.Serve(sapi!, player, req, out string error);
        if (made > 0) Mod.Logger.Audit("{0} quick-crafted {1}x {2}", player.PlayerName, made, req.OutputCode);
        Reply(player, made, error);
    }

    private void Reply(IServerPlayer player, int crafted, string error)
    {
        serverChannel?.SendPacket(new CraftResult { Crafted = crafted, Error = error }, player);
        if (crafted == 0 && error.Length > 0) sapi!.SendIngameError(player, "quickcraft", Lang.GetL(player.LanguageCode, error));
    }

    // ------------------------------------------------------------------ client

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        try
        {
            Config = (api.LoadModConfig<QuickCraftConfig>(QuickCraftConfig.FileName) ?? new QuickCraftConfig()).Clamped();
            api.StoreModConfig(Config, QuickCraftConfig.FileName);
        }
        catch (Exception e)
        {
            Mod.Logger.Error("Could not read ModConfig/{0}, using defaults: {1}", QuickCraftConfig.FileName, e.Message);
            Config = new QuickCraftConfig();
        }

        clientChannel = api.Network.GetChannel(ChannelName).SetMessageHandler<CraftResult>(OnCraftResult);

        api.Input.RegisterHotKey(HotKeyCode, Lang.Get("quickcraft:hotkey"), GlKeys.R, HotkeyType.CharacterControls);
        api.Input.GetHotKeyByCode(HotKeyCode).TriggerOnUpAlso = true;
        api.Input.SetHotKeyHandler(HotKeyCode, OnHotKey);
        api.Event.KeyUp += OnKeyUp;
        api.Event.MouseWheelMove += OnMouseWheel;
        api.Event.LevelFinalize += () => Planner.ClearCache();
    }

    /// <summary>The bound key's code, for spotting its release.</summary>
    internal int BoundKey => capi?.Input.GetHotKeyByCode(HotKeyCode)?.CurrentMapping?.KeyCode ?? -1;

    private bool OnHotKey(KeyCombination comb)
    {
        if (capi == null) return false;
        if (comb.OnKeyUp)
        {
            dialog?.OnHotKeyReleased();
            return true;
        }
        if (dialog?.IsOpened() == true) return true;   // key repeat
        if (capi.World.Player?.Entity == null) return false;

        dialog ??= new GuiDialogQuickCraft(capi, this);
        dialog.Open();
        return true;
    }

    /// <summary>The key-up reaches every listener here first, whichever dialog has focus.</summary>
    private void OnKeyUp(KeyEvent e)
    {
        if (dialog?.IsOpened() == true && e.KeyCode == BoundKey) dialog.OnHotKeyReleased();
    }

    private void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (dialog?.IsOpened() == true) dialog.OnWheel(e);
    }

    /// <summary>Ask the server to craft an option (it plans again from its own copy of the inventory).</summary>
    internal bool RequestCraft(WheelOption option, PinMode mode, int times)
    {
        if (clientChannel == null || !clientChannel.Connected)
        {
            capi!.TriggerIngameError(this, "quickcraft-noserver", Lang.Get("quickcraft:err-noserver"));
            return false;
        }
        clientChannel.SendPacket(new CraftRequest
        {
            RecipeIndex = option.RecipeIndex,
            OutputCode = CraftExecutor.OutputCode(option.Plan.Recipe),
            Times = times,
            PinMain = mode is PinMode.Main or PinMode.Both,
            PinOffhand = mode is PinMode.Offhand or PinMode.Both,
            IncludeBackpack = Config.IncludeBackpack,
        });
        return true;
    }

    private void OnCraftResult(CraftResult res)
    {
        if (res.Crafted > 0 && Config.Sounds && capi?.World.Player?.Entity is { } e)
            capi.World.PlaySoundAt(new AssetLocation("game:sounds/player/build"), e, null, true, 8, 0.6f);
        dialog?.OnCraftResult(res);
    }

    public override void Dispose()
    {
        if (capi != null)
        {
            capi.Event.KeyUp -= OnKeyUp;
            capi.Event.MouseWheelMove -= OnMouseWheel;
        }
        dialog?.TryClose();
        dialog?.Dispose();
        dialog = null;
        Planner.ClearCache();
        WheelOptions.ResetCache();
    }
}
