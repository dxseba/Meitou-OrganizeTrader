using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Modding;

namespace Meitou.OrganizeTrader;

/// <summary>
/// The three Harmony patches: a postfix on <c>TradeWindows.BindTraderGeometry</c> that cuts <see cref="CutTop"/> and
/// <see cref="CutBottom"/> pixels off the stock's scroll view (room for the controls' rows, as the original reserves it), a transpiler on
/// <c>ScreenOverrides.Ask</c> that lifts the 512-widget cap for this mod's own override sources only (every other source keeps it), and a postfix on
/// <c>MyGuiScreenHost.ArrangeOverlayEdits</c> that notes whether the query box has the keys (<see cref="Typing"/>). All are
/// display only; a fault leaves the engine's behaviour, logged once.
/// </summary>
static class Patches
{
    const string Ui = "Meitou.Game.Ui.";
    const string View = "scrollview_backpack_content";

    /// <summary>
    /// The most widgets this mod's override sources are asked for per frame.
    /// </summary>
    const int OwnLimit = 8192;

    /// <summary>
    /// The pixels the scroll view should lose at its top and bottom (0: none); set by the controls, read at the next bind.
    /// </summary>
    public static float CutTop, CutBottom;

    /// <summary>
    /// The content's height in pixels, set by the controls: the unit of the Faithful interface's fractions.
    /// </summary>
    public static float ContentHeight;

    /// <summary>
    /// The scroll view's place in the content before the last bind's cuts, in pixels; null while unknown. The cuts are measured against it, not
    /// against the drawn view, whose rounding to whole pixels would move them from frame to frame.
    /// </summary>
    public static UiRect? Uncut;

    /// <summary>
    /// Whether the query box had the keys at the last arrangement (an extension is not told of its text box's focus).
    /// </summary>
    public static bool Typing;

    static ModContext? s_context;
    static string s_owner = "";
    static Func<object, string>? s_ownerOf;
    static int s_faulted;

    public static void Install(ModContext context, string owner)
    {
        s_context = context;
        s_owner = owner;
        var assembly = typeof(Game.Ui.UiHost).Assembly;
        Geometry(context, assembly.GetType(Ui + "TradeWindows"));
        Limit(context, assembly.GetType(Ui + "ScreenOverrides"));
        Focus(context);
    }

    static void Focus(ModContext context)
    {
        if (AccessTools.Method(typeof(Game.Ui.MyGuiScreenHost), "ArrangeOverlayEdits") is not { } arrange)
        {
            context.LogError("MyGuiScreenHost.ArrangeOverlayEdits not found: the query box does not show when it has the keys");
            return;
        }

        context.Harmony.Patch(arrange, postfix: new HarmonyMethod(typeof(Patches), nameof(FocusPostfix)));
    }

    static void Geometry(ModContext context, Type? windows)
    {
        if (windows is null || AccessTools.Method(windows, "BindTraderGeometry") is not { } bind)
        {
            context.LogError("TradeWindows.BindTraderGeometry not found: the controls may lie over the stock");
            return;
        }

        context.Harmony.Patch(bind, postfix: new HarmonyMethod(typeof(Patches), nameof(GeometryPostfix)));
    }

    static void Limit(ModContext context, Type? overrides)
    {
        var entry = overrides?.GetNestedType("Entry", AccessTools.all);
        var ask = overrides is null ? null : AccessTools.Method(overrides, "Ask");
        var owner = entry is null ? null : AccessTools.PropertyGetter(entry, "Owner");
        if (ask is null || owner is null)
        {
            context.LogError("ScreenOverrides.Ask not found: stocks over 512 items are rearranged in part");
            return;
        }

        s_ownerOf = e => owner.Invoke(e, null) as string ?? "";
        context.Harmony.Patch(ask, transpiler: new HarmonyMethod(typeof(Patches), nameof(LimitTranspiler)));
    }

#pragma warning disable IDE1006 // Harmony's injected parameter names
    static void GeometryPostfix(UiBindings b)
    {
        try
        {
            Uncut = null;

            // The Meitou interface places the view in pixels, the Faithful one in fractions of the content.
            if (b.LocalPositions.TryGetValue(View, out var local))
            {
                Uncut = local;
                b.LocalPositions[View] = Cut(local, 1);
            }
            else
            {
                var view = b.RelativePositions.Keys.FirstOrDefault(w => w.Name == View);
                if (view is null || ContentHeight <= 0) return;

                var bound = b.RelativePositions[view];
                Uncut = bound with { Y = bound.Y * ContentHeight, Height = bound.Height * ContentHeight };
                b.RelativePositions[view] = Cut(bound, ContentHeight);
            }
        }
        catch (Exception e)
        {
            Fault("shortening the stock view", e);
        }
    }

    static void FocusPostfix(Game.Ui.MyGuiScreenHost __instance)
    {
        try
        {
            Typing = __instance.Focus is { Screen: Game.Ui.MyGuiScreenHost.OverlayScreen } focus
                && focus.Widget.EndsWith("/" + TraderControls.Edit, StringComparison.Ordinal);
        }
        catch (Exception e)
        {
            Typing = false;
            Fault("reading the query box's focus", e);
        }
    }
#pragma warning restore IDE1006

    /// <summary>
    /// <paramref name="r"/>, in units of <paramref name="unit"/> pixels, less the cuts; as it is when nothing would be left of it.
    /// </summary>
    static UiRect Cut(UiRect r, float unit)
    {
        float height = r.Height - (CutTop + CutBottom) / unit;
        return height > 0 ? r with { Y = r.Y + CutTop / unit, Height = height } : r;
    }

    /// <summary>
    /// <c>Ask</c> with its widget cap (the constant 512) replaced by <see cref="CapOf"/> of its entry (argument 0).
    /// </summary>
    static IEnumerable<CodeInstruction> LimitTranspiler(IEnumerable<CodeInstruction> code)
    {
        var cap = AccessTools.Method(typeof(Patches), nameof(CapOf));
        foreach (var instruction in code)
        {
            if (instruction.opcode == OpCodes.Ldc_I4 && instruction.operand is int and 512)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                yield return new CodeInstruction(OpCodes.Call, cap);
                continue;
            }

            yield return instruction;
        }
    }

    /// <summary>
    /// The cap for one override source: higher for this mod's own, 512 for any other's (and after a fault).
    /// </summary>
    public static int CapOf(object entry)
    {
        try
        {
            return s_ownerOf is { } of && of(entry) == s_owner ? OwnLimit : 512;
        }
        catch (Exception e)
        {
            Fault("reading an override source's owner", e);
            return 512;
        }
    }

    static void Fault(string what, Exception e)
    {
        if (Interlocked.Exchange(ref s_faulted, 1) == 0) s_context?.LogError($"{what} failed, the engine's behaviour kept: {e}");
    }
}
