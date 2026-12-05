using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using NvVfgVk.Core.Settings;
using NvVfgVk.Core.Swapchains;

namespace NvVfgVk.Overlay;

/// <summary>
/// The menu drawn with Dear ImGui: a <see cref="MenuModel"/> and a <see cref="MenuInput"/> in, lists of triangles out
/// (<see cref="DrawData"/>) for <see cref="MenuRenderer"/> or any renderer. This and the renderer are all that knows
/// the toolkit.
/// <para>
/// Dear ImGui keeps one context for the process here, and everything is called from one thread at a time: the host
/// draws under the lock it presents under. A frame makes no managed object: labels are UTF-8 held by the model, and
/// text that changes is written into a buffer on the stack.
/// </para>
/// </summary>
public sealed unsafe class ImGuiMenu : IDisposable
{
    /// <summary>The height of the text at scale 1 on a picture 1080 pixels high, in pixels.</summary>
    private const float TextHeight = 18f;

    /// <summary>The gap between the menu and the picture's edge, likewise.</summary>
    private const float Margin = 24f;

    private const int PageCount = 3;

    /// <summary>The least and the most the menu is scaled by, whatever the setting and the picture's size come to.</summary>
    private const float MinimumScale = 0.7f;

    private const float MaximumScale = 8f;

    /// <summary>A warning's colour: amber, which reads as one on the dark menu, over a game, in SDR and HDR.</summary>
    private static readonly Vector4 WarningColour = new(1f, 0.72f, 0.18f, 1f);

    /// <summary>The mark cut out of the warning sign.</summary>
    private static readonly Vector4 WarningMarkColour = new(0.08f, 0.08f, 0.08f, 1f);

    private static long _toolkitErrors;

    private readonly byte[][] _formats;
    private readonly nint _font;
    private ImGuiContextPtr _context;
    private ImGuiStyle _plainStyle;
    private float _scale;
    private bool _focus = true;
    private bool _highlightFirst = true;
    private MenuPage _drawn;

    /// <summary>Escape stopped a key control's listening, and is nobody else's until it has been let go of.</summary>
    private bool _escapeTaken;

    private ImGuiMenu(ImGuiContextPtr context, nint font)
    {
        _context = context;
        _font = font;
        var controls = MenuModel.Controls;
        _formats = new byte[controls.Length][];
        for (var i = 0; i < controls.Length; i++)
        {
            // printf's form, which is what the toolkit takes: "%.0f nits", and "%.0f%%" for a percentage, whose sign
            // follows the number without a space.
            var unit = System.Text.Encoding.UTF8.GetString(controls[i].Unit);
            unit = unit.Length == 0 ? "" : unit == "%" ? "%%" : " " + unit.Replace("%", "%%", StringComparison.Ordinal);
            _formats[i] = MenuText.Terminated($"%.{controls[i].Decimals}f{unit}");
        }
    }

    /// <summary>What the last <see cref="Frame"/> drew, until the next one. Null before the first.</summary>
    public ImDrawData* DrawData { get; private set; }

    /// <summary>Makes the menu with the font this library carries. <see cref="ImGuiLibrary.TryLoad"/> must have succeeded.</summary>
    public static ImGuiMenu Create() => Create(MenuResources.Font());

    /// <summary>Makes the menu. <see cref="ImGuiLibrary.TryLoad"/> must have succeeded.</summary>
    /// <param name="font">A TrueType font, whole. It is copied.</param>
    public static ImGuiMenu Create(ReadOnlySpan<byte> font)
    {
        if (!ImGuiLibrary.IsLoaded)
        {
            throw new InvalidOperationException("Dear ImGui's library is not loaded.");
        }

        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        var io = ImGui.GetIO();

        // Nothing is read from or written to the game's directory.
        io.IniFilename = null;
        io.LogFilename = null;
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard | ImGuiConfigFlags.NoMouseCursorChange;

        // What the toolkit can put right itself (a window or a list left open at the end of a frame) it puts right
        // and counts: its other ways of saying so are an assertion, and a failed assertion ends the game, or a
        // note drawn over the menu. It insists on being heard somewhere, so it is given somebody to tell.
        io.ConfigErrorRecovery = true;
        io.ConfigErrorRecoveryEnableAssert = false;
        io.ConfigErrorRecoveryEnableDebugLog = false;
        io.ConfigErrorRecoveryEnableTooltip = false;
        context.Handle->ErrorCallback = (void*)(delegate* unmanaged<ImGuiContext*, void*, byte*, void>)&OnToolkitError;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures | ImGuiBackendFlags.RendererHasVtxOffset;

        // The font's bytes stay where they are for as long as the context lives: the atlas reads them whenever a
        // size it has not drawn yet is asked for.
        var copy = (nint)NativeMemory.Alloc((nuint)font.Length);
        font.CopyTo(new Span<byte>((void*)copy, font.Length));
        var config = ImGui.ImFontConfig();
        config.FontDataOwnedByAtlas = false;
        io.Fonts.AddFontFromMemoryTTF((void*)copy, font.Length, TextHeight, config);
        config.Destroy();

        ImGui.StyleColorsDark();
        var style = ImGui.GetStyle();
        style.WindowRounding = 6f;
        style.FrameRounding = 4f;
        style.GrabRounding = 4f;
        style.WindowBorderSize = 1f;
        style.FontSizeBase = TextHeight;

        var menu = new ImGuiMenu(context, copy);
        menu._plainStyle = *style.Handle;
        return menu;
    }

    /// <summary>How many pieces of memory the toolkit holds at this moment: for tests that look for one that is never given back.</summary>
    internal int ToolkitAllocations
    {
        get
        {
            ref var counted = ref _context.Handle->DebugAllocInfo;
            return counted.TotalAllocCount - counted.TotalFreeCount;
        }
    }

    /// <summary>The menu has just been opened: the next frame gives it the keyboard's attention.</summary>
    public void Opened()
    {
        _focus = true;
        _highlightFirst = true;
    }

    /// <summary>
    /// Draws one frame of the menu: tells the toolkit what <paramref name="input"/> says, shows
    /// <paramref name="model"/>, writes what the person changed back into it, and leaves the triangles in
    /// <see cref="DrawData"/>. Allocates nothing on the managed heap.
    /// </summary>
    public void Frame(MenuModel model, in MenuInput input)
    {
        ArgumentNullException.ThrowIfNull(model);
        ObjectDisposedException.ThrowIf(_context.IsNull, this);
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(Math.Max(input.Width, 1), Math.Max(input.Height, 1));
        io.DeltaTime = float.IsFinite(input.Seconds) ? Math.Clamp(input.Seconds, 1e-4f, 1f) : 1f / 60f;

        // Escape while a key control listens stops it, and while it is held it is neither the toolkit's (which would
        // take the highlight away) nor the menu's (which would close).
        var keys = input;
        if (_escapeTaken && ((keys.Held | keys.Pressed) & MenuKeys.Cancel) == 0)
        {
            _escapeTaken = false;
        }

        if ((keys.Pressed & MenuKeys.Cancel) != 0 && model.Recording is not null)
        {
            model.Recording = null;
            _escapeTaken = true;
        }

        if (_escapeTaken)
        {
            keys.Pressed &= ~MenuKeys.Cancel;
            keys.Held &= ~MenuKeys.Cancel;
        }

        Tell(io, keys);

        // Sized for the picture: the same share of a 2160-line picture as of a 1080-line one. Never so small that
        // its letters cannot be read (thirteen pixels), nor bigger than anything could want.
        var scale = Math.Clamp(model.Overlay.Scale * input.Height / 1080f, MinimumScale, MaximumScale);
        if (scale != _scale)
        {
            _scale = scale;
            var style = ImGui.GetStyle();
            *style.Handle = _plainStyle;
            style.ScaleAllSizes(scale);
            style.FontScaleDpi = scale;

            // Scaling rounds sizes down, and the toolkit asserts that these two have not reached nothing. Its
            // assertions are in the library as packaged, and one that fails ends the game.
            style.WindowBorderHoverPadding = Math.Max(style.WindowBorderHoverPadding, 1f);
            style.WindowMinSize = Vector2.Max(style.WindowMinSize, Vector2.One);
        }

        // Asked before the toolkit hears of the keys: Escape closes what is open inside the menu first (a list of
        // choices, a slider that was pressed), and the menu itself only when nothing is.
        var inside = ImGuiP.GetActiveID() != 0 || ImGui.IsPopupOpen((byte*)null, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

        ImGui.NewFrame();
        try
        {
            Draw(model, in keys, io, scale, inside);
        }
        catch
        {
            // The frame is ended whatever happened in it, or the next one would begin inside this one.
            ImGui.EndFrame();
            throw;
        }

        ImGui.Render();
        DrawData = ImGui.GetDrawData().Handle;
    }

    /// <summary>How many times the toolkit put right a mistake in how it was called. None is expected.</summary>
    public static long ToolkitErrors => Interlocked.Read(ref _toolkitErrors);

    [UnmanagedCallersOnly]
    private static void OnToolkitError(ImGuiContext* context, void* userData, byte* message) => Interlocked.Increment(ref _toolkitErrors);

    private void Draw(MenuModel model, in MenuInput input, ImGuiIOPtr io, float scale, bool inside)
    {
        Place(model.Overlay.Position, io.DisplaySize, Margin * scale);
        ImGui.SetNextWindowBgAlpha(model.Overlay.Opacity);
        if (_focus)
        {
            ImGui.SetNextWindowFocus();
            _focus = false;
        }

        const ImGuiWindowFlags Flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
        if (ImGui.Begin("nv-vfg-vk"u8, Flags))
        {
            Pages(model, input);
        }

        ImGui.End();

        if ((input.Pressed & MenuKeys.Cancel) != 0 && !inside)
        {
            model.Requests |= MenuRequests.Close;
        }

        // A press of the pointer beside the menu takes the keys from it, and there is nothing else here to have them.
        if (_context.Handle->NavWindow == null)
        {
            _focus = true;
        }

        if (!input.HasPointer)
        {
            // With the keys alone the highlight is the only sign of where they are: it is always shown. (The
            // toolkit hides it until a key has moved it, which is right only where there is a pointer.)
            ImGui.SetNavCursorVisible(true);
        }
    }

    public void Dispose()
    {
        if (_context.IsNull)
        {
            return;
        }

        DrawData = null;
        ImGui.DestroyContext(_context);
        _context = default;
        NativeMemory.Free((void*)_font);
    }

    private static void Tell(ImGuiIOPtr io, in MenuInput input)
    {
        Key(io, input, MenuKeys.Up, ImGuiKey.UpArrow);
        Key(io, input, MenuKeys.Down, ImGuiKey.DownArrow);
        Key(io, input, MenuKeys.Left, ImGuiKey.LeftArrow);
        Key(io, input, MenuKeys.Right, ImGuiKey.RightArrow);
        Key(io, input, MenuKeys.Accept, ImGuiKey.Enter);
        Key(io, input, MenuKeys.Press, ImGuiKey.Space);
        Key(io, input, MenuKeys.Cancel, ImGuiKey.Escape);
        Key(io, input, MenuKeys.Home, ImGuiKey.Home);
        Key(io, input, MenuKeys.End, ImGuiKey.End);

        // Tab and the page keys turn the menu's pages (Pages); the toolkit would do other things with them.

        io.MouseDrawCursor = input.HasPointer;
        if (input.HasPointer)
        {
            io.AddMousePosEvent(input.PointerX, input.PointerY);
            io.AddMouseButtonEvent(0, (input.Buttons & MenuButtons.Left) != 0);
            io.AddMouseButtonEvent(1, (input.Buttons & MenuButtons.Right) != 0);
            io.AddMouseButtonEvent(2, (input.Buttons & MenuButtons.Middle) != 0);
            if (input.Wheel != 0f)
            {
                io.AddMouseWheelEvent(0f, input.Wheel);
            }
        }
        else
        {
            // Gone, and with it whatever it held: a slider that was being dragged is let go of where it is. Told of
            // the buttons first, the toolkit lets go before it hears that the pointer is nowhere; told only that,
            // it would take the pointer to be at the slider's far left with the button still down.
            io.AddMouseButtonEvent(0, false);
            io.AddMouseButtonEvent(1, false);
            io.AddMouseButtonEvent(2, false);
            io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
        }
    }

    private static void Key(ImGuiIOPtr io, in MenuInput input, MenuKeys key, ImGuiKey toolkitKey)
    {
        var held = (input.Held & key) != 0;
        if (!held && (input.Pressed & key) != 0)
        {
            // Down and up again between two frames: the toolkit is told both, and takes them a frame apart.
            io.AddKeyEvent(toolkitKey, true);
        }

        // Telling it what it already knows adds nothing to its queue.
        io.AddKeyEvent(toolkitKey, held);
    }

    private static void Place(OverlayPosition position, Vector2 picture, float margin)
    {
        var (x, y) = position switch
        {
            OverlayPosition.TopRight => (1f, 0f),
            OverlayPosition.BottomLeft => (0f, 1f),
            OverlayPosition.BottomRight => (1f, 1f),
            OverlayPosition.Center => (0.5f, 0.5f),
            _ => (0f, 0f),
        };
        var at = new Vector2(margin + ((picture.X - (2 * margin)) * x), margin + ((picture.Y - (2 * margin)) * y));
        ImGui.SetNextWindowPos(at, ImGuiCond.Always, new Vector2(x, y));
    }

    /// <summary>
    /// A save button: <paramref name="saved"/> for a moment after it saved, <paramref name="label"/> otherwise, with the
    /// one identity (after ###), so the highlight stays on it, and the width of what it says otherwise, so the row does
    /// not move. <paramref name="text"/> is the label as it is shown.
    /// </summary>
    private static bool SaveButton(ReadOnlySpan<byte> text, ReadOnlySpan<byte> label, ReadOnlySpan<byte> savedLabel, bool saved)
    {
        var width = ImGui.CalcTextSize(text).X + (2f * ImGui.GetStyle().FramePadding.X);
        return ImGui.Button(saved ? savedLabel : label, new Vector2(width, 0f));
    }

    private void Pages(MenuModel model, in MenuInput input)
    {
        if (!ImGui.BeginTabBar("pages"u8))
        {
            return;
        }

        // Tab and Page Down turn to the next page, Shift with Tab and Page Up to the one before, round and round.
        var turn = (input.Pressed & (MenuKeys.Next | MenuKeys.PageDown | MenuKeys.PageUp)) switch
        {
            MenuKeys.Next => (input.Held & MenuKeys.Shift) != 0 ? -1 : 1,
            MenuKeys.PageDown => 1,
            MenuKeys.PageUp => -1,
            _ => 0,
        };
        var turned = turn == 0 ? (MenuPage)(-1) : (MenuPage)(((int)model.Page + turn + PageCount) % PageCount);

        if (ImGui.BeginTabItem("Frame generation"u8, Selected(turned, MenuPage.Frames)))
        {
            Turned(model, MenuPage.Frames, hasControls: true);
            FrameStatus(model);
            ImGui.Separator();
            Controls(model, MenuPage.Frames, input);
            ImGui.Separator();
            if (SaveButton("Save for this game"u8, "Save for this game###game"u8, "Saved###game"u8, (model.Saved & MenuRequests.SaveForGame) != 0))
            {
                model.Requests |= MenuRequests.SaveForGame;
            }

            ImGui.SameLine();
            if (SaveButton("Save for all games"u8, "Save for all games###all"u8, "Saved###all"u8, (model.Saved & MenuRequests.SaveForAll) != 0))
            {
                model.Requests |= MenuRequests.SaveForAll;
            }

            ImGui.SameLine();
            if (ImGui.Button("Reset"u8))
            {
                model.Requests |= MenuRequests.Reset;
            }

            if (!model.Message.IsEmpty)
            {
                Wrapped(model.Message.Text);
            }

            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Status"u8, Selected(turned, MenuPage.Status)))
        {
            Turned(model, MenuPage.Status, hasControls: false);
            Status(model);
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Menu"u8, Selected(turned, MenuPage.Menu)))
        {
            Turned(model, MenuPage.Menu, hasControls: true);
            Controls(model, MenuPage.Menu, input);
            ImGui.Separator();
            if (ImGui.Button("Default keys"u8))
            {
                model.Requests |= MenuRequests.DefaultKeys;
            }

            if (!model.Message.IsEmpty)
            {
                Wrapped(model.Message.Text);
            }

            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    /// <summary>
    /// A page is about to be drawn, its tab having just been. When it is not the page drawn last, or the menu has
    /// just been opened, the highlight is sent to the first control on it, or to its tab when it has none: where it
    /// was is no longer there.
    /// </summary>
    private void Turned(MenuModel model, MenuPage page, bool hasControls)
    {
        model.Page = page;
        if (_drawn != page)
        {
            // A key control that listens is on the page that was left.
            _drawn = page;
            _highlightFirst = true;
            model.Recording = null;
        }

        // Only of the window the keys are in, which the menu's is from the frame after it was last given them: the
        // toolkit asserts it, and its assertions are in the library as packaged. One that fails ends the game.
        var window = ImGuiP.GetCurrentWindow();
        if (_highlightFirst && _context.Handle->NavWindow == window.Handle)
        {
            _highlightFirst = false;
            if (hasControls)
            {
                ImGuiP.NavInitWindow(window, true);
            }
            else
            {
                // The last thing drawn is the page's own tab.
                ImGuiP.FocusItem();
            }
        }
    }

    private static ImGuiTabItemFlags Selected(MenuPage turned, MenuPage page) => turned == page ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

    /// <summary>
    /// Left and right on the control the keys have brought the highlight to: how many steps to move it, which is none
    /// when it is not highlighted, when the pointer has hold of it, or when neither key went down. A key that is
    /// held repeats; with Shift a step is ten.
    /// </summary>
    private static int Steps(in MenuInput input)
    {
        if (!ImGui.IsItemFocused() || ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            return 0;
        }

        var steps = (ImGui.IsKeyPressed(ImGuiKey.RightArrow, true) ? 1 : 0) - (ImGui.IsKeyPressed(ImGuiKey.LeftArrow, true) ? 1 : 0);
        return (input.Held & MenuKeys.Shift) != 0 ? steps * 10 : steps;
    }

    /// <summary>
    /// What frame generation is doing on this swapchain, at the top of its page: the state in a few words, the rates
    /// and the cost where they are known, and why it is not available where it is not.
    /// </summary>
    private static void FrameStatus(MenuModel model)
    {
        var status = model.Status;
        Span<byte> buffer = stackalloc byte[128];
        var warning = IsWarning(model);
        if (warning)
        {
            WarningSign();
            ImGui.PushStyleColor(ImGuiCol.Text, WarningColour);
            ImGui.TextUnformatted(model.Warning.Text);
            ImGui.PopStyleColor();
        }
        else
        {
            var headline = new LineWriter(buffer);
            switch (status.Frames)
            {
                case VfgState.Generating:
                    headline.Add("Generating "u8);
                    headline.Add(status.Multiplier);
                    headline.Add("x"u8);
                    break;
                case VfgState.Loading:
                    headline.Add("Loading VFG"u8);
                    break;
                case VfgState.Off:
                    headline.Add("Off"u8);
                    break;
                case VfgState.Waiting:
                    headline.Add("Waiting"u8);
                    break;
                default:
                    headline.Add("Not available"u8);
                    break;
            }

            headline.Terminate();
            ImGui.TextUnformatted(headline.Written);
        }

        var line = new LineWriter(buffer);
        Rates(ref line, status);
        if (!line.Written.IsEmpty)
        {
            line.Terminate();
            ImGui.TextUnformatted(line.Written);
        }

        Reasons(model, warning);
    }

    /// <summary>Whether what the status says is a warning: frames are not made for a reason the person can do something about.</summary>
    private static bool IsWarning(MenuModel model) => model.Status.Frames == VfgState.Waiting && !model.Warning.IsEmpty;

    /// <summary>Why frames are not made, and what to do about it where there is something: a warning's reason in its colour.</summary>
    private static void Reasons(MenuModel model, bool warning)
    {
        if (model.Status.Frames is not (VfgState.Unavailable or VfgState.Waiting) || model.Reason.IsEmpty)
        {
            return;
        }

        if (warning)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, WarningColour);
        }

        Wrapped(model.Reason.Text);
        if (warning)
        {
            ImGui.PopStyleColor();
        }

        if (!model.Advice.IsEmpty)
        {
            Wrapped(model.Advice.Text);
        }
    }

    /// <summary>
    /// A warning sign the height of a line of text, before what is drawn next on the same line: an amber triangle with
    /// an exclamation mark cut out of it. Drawn, not written: the menu's font has no such character.
    /// </summary>
    private static void WarningSign()
    {
        var size = ImGui.GetTextLineHeight();
        var at = ImGui.GetCursorScreenPos();
        var list = ImGui.GetWindowDrawList();
        var x = at.X + (size * 0.5f);
        list.AddTriangleFilled(new Vector2(x, at.Y + (size * 0.06f)), new Vector2(at.X + size, at.Y + (size * 0.94f)), new Vector2(at.X, at.Y + (size * 0.94f)), ImGui.GetColorU32(WarningColour));
        var mark = ImGui.GetColorU32(WarningMarkColour);
        list.AddLine(new Vector2(x, at.Y + (size * 0.36f)), new Vector2(x, at.Y + (size * 0.66f)), mark, size * 0.11f);
        list.AddCircleFilled(new Vector2(x, at.Y + (size * 0.80f)), size * 0.065f, mark);
        ImGui.Dummy(new Vector2(size, size));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
    }

    /// <summary>"game 60 fps, output 120 fps, 2.1 ms a frame", of what is known; nothing when nothing is.</summary>
    private static void Rates(ref LineWriter line, in MenuStatus status)
    {
        var first = true;
        if (status.GameFps > 0f)
        {
            line.Add("game "u8);
            line.Add(status.GameFps, 0);
            line.Add(" fps"u8);
            first = false;
        }

        if (status.OutputFps > 0f)
        {
            line.Add(first ? "output "u8 : ", output "u8);
            line.Add(status.OutputFps, 0);
            line.Add(" fps"u8);
            first = false;
        }

        if (status.GenerationMs > 0f)
        {
            line.Add(first ? ""u8 : ", "u8);
            line.Add(status.GenerationMs, 1);
            line.Add(" ms a frame"u8);
        }
    }

    /// <summary>
    /// What is added to the list after this is drawn with its white at so many nits, and with 0 at the menu's white
    /// again: a command that draws nothing and that <see cref="MenuRenderer"/> knows by its callback, which is how
    /// the toolkit lets a list carry a word for whoever draws it.
    /// </summary>
    internal static void Luminance(ImDrawListPtr list, float nits)
    {
        list.AddDrawCmd();
        var commands = &list.Handle->CmdBuffer;
        var command = &commands->Data[commands->Size - 1];
        command->UserCallback = MenuRenderer.LuminanceMarker;
        command->UserCallbackData = (void*)(nuint)BitConverter.SingleToUInt32Bits(nits);
        list.AddDrawCmd();
    }

    private void Controls(MenuModel model, MenuPage page, in MenuInput input)
    {
        var controls = MenuModel.Controls;
        for (var i = 0; i < controls.Length; i++)
        {
            if (controls[i].Page == page)
            {
                Control(model, i, input);
            }
        }
    }

    /// <summary>One control, where it is one that is shown now.</summary>
    private void Control(MenuModel model, int i, in MenuInput input)
    {
        var control = MenuModel.Controls[i];
        if (!model.IsShown(control))
        {
            return;
        }

        var value = model.Get(control.Setting);
        switch (control.Kind)
        {
            case MenuControlKind.Toggle:
                var on = value != 0f;
                if (ImGui.Checkbox(control.Label, ref on))
                {
                    model.Set(control.Setting, on ? 1f : 0f);
                }

                break;

            case MenuControlKind.Choice:
                var chosen = Math.Clamp((int)value, 0, control.ChoiceCount - 1);
                if (ImGui.BeginCombo(control.Label, control.Choice(chosen)))
                {
                    for (var c = 0; c < control.ChoiceCount; c++)
                    {
                        if (ImGui.Selectable(control.Choice(c), c == chosen))
                        {
                            model.Set(control.Setting, c);
                        }

                        if (c == chosen)
                        {
                            ImGui.SetItemDefaultFocus();
                        }
                    }

                    ImGui.EndCombo();
                }
                else if (Steps(input) is not 0 and var turn)
                {
                    // Without opening the list: the next name, or the one before.
                    model.Set(control.Setting, Math.Clamp(chosen + Math.Sign(turn), 0, control.ChoiceCount - 1));
                }

                break;

            case MenuControlKind.Key:
                // The control's name in the toolkit is its own and not its text, which changes while it listens: the
                // highlight stays on it.
                Span<byte> text = stackalloc byte[MenuLine.Capacity + 16];
                var line = new LineWriter(text);
                var name = model.KeyName(control.Setting);
                line.Add(value != 0f ? "Press a key (Escape: cancel)"u8 : name.IsEmpty ? "None"u8 : name.Text);
                line.Add("###key"u8);
                line.Terminate();
                ImGui.PushID(i);
                if (ImGui.Button(line.Written, new Vector2(ImGui.CalcItemWidth(), 0f)))
                {
                    model.Set(control.Setting, value != 0f ? 0f : 1f);
                }

                ImGui.PopID();
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.TextUnformatted(control.Label);
                break;

            default:
                var dragged = value;
                var changed = ImGui.SliderFloat(control.Label, ref dragged, control.Minimum, control.Maximum, _formats[i], ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.NoInput);
                if (Steps(input) is not 0 and var steps)
                {
                    // The toolkit wants a slider pressed before the keys move it, and then moves it by a
                    // hundredth of its range, which for some of these is less than a step and so nothing. Here
                    // the keys move it as soon as it is highlighted, pressed or not, by the control's own step.
                    model.Set(control.Setting, value + (steps * control.Step));
                }
                else if (changed)
                {
                    model.Set(control.Setting, dragged);
                }

                break;
        }
    }

    private static void Status(MenuModel model)
    {
        var status = model.Status;
        Span<byte> buffer = stackalloc byte[128];

        // The values in one column, clear of the longest label.
        var column = ImGui.CalcTextSize("Game frames a second"u8).X + ImGui.GetFontSize();

        if (!model.Game.IsEmpty)
        {
            Line("Game"u8, model.Game.Text, column);
        }

        var line = new LineWriter(buffer);
        line.Add(status.Width);
        line.Add(" x "u8);
        line.Add(status.Height);
        Line("Picture"u8, line, column);

        if (!model.Source.IsEmpty)
        {
            Line("From"u8, model.Source.Text, column);
        }

        line = new LineWriter(buffer);
        switch (status.Frames)
        {
            case VfgState.Generating:
                line.Add("generating "u8);
                line.Add(status.Multiplier);
                line.Add("x"u8);
                break;
            case VfgState.Loading:
                line.Add("loading VFG"u8);
                break;
            case VfgState.Off:
                line.Add("off"u8);
                break;
            case VfgState.Waiting:
                line.Add("waiting"u8);
                break;
            default:
                line.Add("not available"u8);
                break;
        }

        Line("Frame generation"u8, line, column);
        if (status.GameFps > 0f)
        {
            line = new LineWriter(buffer);
            line.Add(status.GameFps, 0);
            Line("Game frames a second"u8, line, column);
        }

        if (status.OutputFps > 0f)
        {
            line = new LineWriter(buffer);
            line.Add(status.OutputFps, 0);
            Line("Shown a second"u8, line, column);
        }

        if (status.GenerationMs > 0f)
        {
            line = new LineWriter(buffer);
            line.Add(status.GenerationMs, 2);
            line.Add(" ms"u8);
            Line("Generating a frame"u8, line, column);
        }

        if (status.PresentMedianNs > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.PresentMedianNs / 1000.0, 1);
            line.Add(" µs at the median, "u8);
            line.Add(status.PresentHighNs / 1000.0, 1);
            line.Add(" µs at the 99th percentile"u8);
            Line("Added to a present"u8, line, column);
        }


        if (status.GpuMemoryBytes > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.GpuMemoryBytes / (1024 * 1024));
            line.Add(" MiB"u8);
            Line("GPU memory"u8, line, column);
        }

        if (status.Frames is VfgState.Unavailable or VfgState.Waiting && !model.Reason.IsEmpty)
        {
            ImGui.Separator();
            var warning = IsWarning(model);
            if (warning)
            {
                WarningSign();
                ImGui.PushStyleColor(ImGuiCol.Text, WarningColour);
                ImGui.TextUnformatted(model.Warning.Text);
                ImGui.PopStyleColor();
            }

            Reasons(model, warning);
        }
    }

    /// <summary>A sentence, on as many lines as it needs. Never given to the toolkit as a format: it is the host's words.</summary>
    private static void Wrapped(ReadOnlySpan<byte> text)
    {
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private static void Line(ReadOnlySpan<byte> label, LineWriter value, float column)
    {
        value.Terminate();
        Line(label, value.Written, column);
    }

    /// <summary>A label and its value, the values of all lines in one column.</summary>
    private static void Line(ReadOnlySpan<byte> label, ReadOnlySpan<byte> value, float column)
    {
        ImGui.TextUnformatted(label);
        ImGui.SameLine(column);
        ImGui.TextUnformatted(value);
    }
}
