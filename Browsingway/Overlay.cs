using Browsingway.Common.Ipc;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace Browsingway;

internal class Overlay : IDisposable
{
	private readonly InlayConfiguration _overlayConfig;

	private readonly RenderProcess _renderProcess;
	private bool _captureCursor;
	private ImGuiMouseCursor _cursor;

	private bool _mouseInWindow;

	private bool _resizing;
	private Vector2 _size;
	private bool _hasRenderError = false;
	private SharedTextureHandler? _textureHandler;
	private Exception? _textureRenderException;
	private bool _windowFocused;
	private long _timeLastInCombat;
	private ISharedImmediateTexture? _texErrorIcon;

	// browser state, as last reported by the renderer
	private string _pageUrl = "";
	private string _pageTitle = "";
	private bool _canGoBack;
	private bool _canGoForward;
	private bool _isLoading;

	// toolbar
	private string _address = "";
	private volatile bool _addressActive;
	private volatile bool _focusAddress;
	private Vector2 _pageOrigin;

	public Overlay(RenderProcess renderProcess, InlayConfiguration overlayConfig, string pluginDir)
	{
		_renderProcess = renderProcess;
		// TODO: handle that the correct way
		_renderProcess.Crashed += (_, _) =>
		{
			_size = Vector2.Zero;
			_hasRenderError = true;
		};

		_overlayConfig = overlayConfig;
		_texErrorIcon = Services.TextureProvider.GetFromFile(Path.Combine(pluginDir, "dead.png"));
	}

	public Guid RenderGuid => _overlayConfig.Guid;

	public void Dispose()
	{
		_textureHandler?.Dispose();
		_ = _renderProcess.Rpc?.RemoveOverlay(RenderGuid);
	}

	public void Navigate(string newUrl)
	{
		_ = _renderProcess.Rpc?.Navigate(RenderGuid, newUrl);
	}

	public void SetNavState(string url, string title, bool canGoBack, bool canGoForward, bool isLoading)
	{
		_pageUrl = url;
		_pageTitle = title;
		_canGoBack = canGoBack;
		_canGoForward = canGoForward;
		_isLoading = isLoading;
	}

	/// <summary>F5 and Ctrl+R reload, Alt+Left and Alt+Right go back and forward, Ctrl+L jumps to the address bar.</summary>
	private bool HandleShortcut(VirtualKey key)
	{
		bool ctrl = NativeMethods.IsKeyDown(VirtualKey.Control);
		bool alt = NativeMethods.IsKeyDown(VirtualKey.Alt);
		if (key == VirtualKey.F5 || (ctrl && (int)key == 0x52))
		{
			Command(NativeMethods.IsKeyDown(VirtualKey.Shift) || ctrl ? NavCommand.HardReload : NavCommand.Reload);
			return true;
		}

		if (alt && key == VirtualKey.Left) { Command(NavCommand.Back); return true; }

		if (alt && key == VirtualKey.Right) { Command(NavCommand.Forward); return true; }

		if (ctrl && key == VirtualKey.L)
		{
			_focusAddress = true;
			_windowFocused = false;
			return true;
		}

		return false;
	}

	private void Command(NavCommand command)
	{
		_ = _renderProcess.Rpc?.NavCommand(RenderGuid, command);
	}

	public void InjectUserCss(string css)
	{
		_ = _renderProcess.Rpc?.InjectUserCss(RenderGuid, css);
	}

	public void Zoom(float zoom)
	{
		_ = _renderProcess.Rpc?.Zoom(RenderGuid, zoom);
	}

	public void Mute(bool mute)
	{
		_ = _renderProcess.Rpc?.Mute(RenderGuid, mute);
	}

	public void Debug()
	{
		_ = _renderProcess.Rpc?.Debug(RenderGuid);
	}

	public void SetCursor(Cursor cursor)
	{
		_captureCursor = cursor != Cursor.BrowsingwayNoCapture;
		_cursor = DecodeCursor(cursor);
	}

	public (bool, long) WndProcMessage(WindowsMessage msg, ulong wParam, long lParam)
	{
		if (msg == WindowsMessage.WM_LBUTTONDOWN)
		{
			// this message is only generated when someone clicked on an non ImGui window, meaning we want to loose focus here
			_windowFocused = false;
		}

		// Bail if we're not focused or we're typethrough
		// TODO: Revisit the focus check for UI stuff, might not hold
		if (!_windowFocused || _overlayConfig.TypeThrough || _addressActive) { return (false, 0); }

		KeyEventType? eventType = msg switch
		{
			WindowsMessage.WM_KEYDOWN => KeyEventType.KeyDown,
			WindowsMessage.WM_SYSKEYDOWN => KeyEventType.KeyDown,
			WindowsMessage.WM_KEYUP => KeyEventType.KeyUp,
			WindowsMessage.WM_SYSKEYUP => KeyEventType.KeyUp,
			WindowsMessage.WM_CHAR => KeyEventType.Character,
			WindowsMessage.WM_SYSCHAR => KeyEventType.Character,
			_ => null
		};

		// If the event isn't something we're tracking, bail early with no capture
		if (eventType == null) { return (false, 0); }

		if (eventType == KeyEventType.KeyDown && ShowToolbar && HandleShortcut((VirtualKey)wParam)) { return (true, 0); }

		_ = _renderProcess.Rpc?.KeyEvent(RenderGuid, (int)msg, (int)wParam, (int)lParam);

		// We've handled the input, signal. For these message types, `0` signals a capture.
		return (true, 0);
	}

	public void Render()
	{
		if (_overlayConfig.Hidden || _overlayConfig.Disabled || HiddenByCombatFlags() ||
		    (_overlayConfig.HideInPvP && Services.ClientState.IsPvP))
		{
			_mouseInWindow = false;
			return;
		}

		ImGui.SetNextWindowSize(new Vector2(640, 480), ImGuiCond.FirstUseEver);
		ImGui.Begin($"{_overlayConfig.Name}###{_overlayConfig.Guid}", GetWindowFlags());

		if (_overlayConfig.Fullscreen)
		{
			var screen = ImGui.GetMainViewport();

			// ImGui always leaves a 1px transparent border around the window, so we need to account for that.
			var fsPos = new Vector2(screen.WorkPos.X - 1, screen.WorkPos.Y - 1);
			var fsSize = new Vector2(screen.Size.X + 2 - fsPos.X, screen.Size.Y + 2 - fsPos.Y);

			if (ImGui.GetWindowPos() != fsPos)
			{
				ImGui.SetWindowPos(fsPos, ImGuiCond.Always);
			}

			if (_size.X != fsSize.X || _size.Y != fsSize.Y)
			{
				ImGui.SetWindowSize(fsSize, ImGuiCond.Always);
			}
		}

		if (ShowToolbar) { DrawToolbar(); }

		_pageOrigin = ImGui.GetCursorScreenPos();
		HandleWindowSize();

		// TODO: Browsingway.Renderer can take some time to spin up properly, should add a loading state.
		if (_textureHandler != null && !_hasRenderError)
		{
			HandleMouseEvent();

			ImGui.PushStyleVar(ImGuiStyleVar.Alpha, _overlayConfig.Opacity / 100f);
			_textureHandler.Render();
			ImGui.PopStyleVar();
		}
		else
		{
			if (_texErrorIcon is not null)
			{
				float lineHeight = ImGui.GetTextLineHeight();
				float size = float.Min(_size.X - lineHeight * 3, _size.Y - lineHeight * 3);
				ImGui.NewLine();
				ImGuiHelpers.CenterCursorFor(size);
				ImGui.Image(_texErrorIcon.GetWrapOrEmpty().Handle, new Vector2(size, size));

				ImGui.PushStyleColor(ImGuiCol.Text, 0xFF0000FF);
				if (_textureRenderException is not null)
				{
					ImGuiHelpers.CenteredText("An error occured while building the browser overlay texture:");
					ImGuiHelpers.CenteredText(_textureRenderException.ToString());
				}
				else
				{
					ImGuiHelpers.CenteredText("An error occured while building the browser overlay texture. Check the log for more details.");
				}

				ImGui.PopStyleColor();
			}
		}

		ImGui.End();
	}

	private bool ShowToolbar => _overlayConfig.Toolbar && !_overlayConfig.Locked && !_overlayConfig.ClickThrough && !_overlayConfig.Fullscreen;

	private void DrawToolbar()
	{
		const float rounding = 6f;
		var accent = new Vector4(0.35f, 0.62f, 1f, 1f);
		var draw = ImGui.GetWindowDrawList();
		float button = ImGui.GetFrameHeight();
		float gap = ImGui.GetStyle().ItemSpacing.X;
		float top = ImGui.GetCursorScreenPos().Y;
		float width = ImGui.GetContentRegionAvail().X;

		ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, rounding);
		ImGui.PushStyleColor(ImGuiCol.Button, 0);
		ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.12f));
		ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.2f));

		if (NavButton("back", FontAwesomeIcon.ArrowLeft, _canGoBack, button)) { Command(NavCommand.Back); }

		ImGui.SameLine(0, gap / 2);
		if (NavButton("forward", FontAwesomeIcon.ArrowRight, _canGoForward, button)) { Command(NavCommand.Forward); }

		ImGui.SameLine(0, gap / 2);
		if (NavButton("reload", _isLoading ? FontAwesomeIcon.Times : FontAwesomeIcon.Redo, true, button))
		{
			Command(_isLoading ? NavCommand.Stop : (ImGui.GetIO().KeyShift ? NavCommand.HardReload : NavCommand.Reload));
		}

		ImGui.PopStyleColor(3);

		// The address bar fills the rest of the row. While it is not being edited it shows the page's real address.
		ImGui.SameLine(0, gap);
		ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
		if (!_addressActive) { _address = _pageUrl == "about:blank" ? "" : _pageUrl; }

		if (_focusAddress)
		{
			_focusAddress = false;
			ImGui.SetKeyboardFocusHere();
		}

		ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0f, 0f, 0f, 0.35f));
		ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, button / 2);
		ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(button / 2, ImGui.GetStyle().FramePadding.Y));
		bool submitted = ImGui.InputTextWithHint("##address", "Search or enter an address", ref _address, 2048,
			ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
		ImGui.PopStyleVar(2);
		ImGui.PopStyleColor();

		bool active = ImGui.IsItemActive();
		if (active && !_addressActive) { _windowFocused = false; }

		_addressActive = active;
		if (submitted && _address.Trim().Length > 0) { Navigate(ToUrl(_address)); }

		if (ImGui.IsItemHovered() && _pageTitle.Length > 0 && !active) { ImGui.SetTooltip(_pageTitle); }

		ImGui.PopStyleVar();

		// Thin progress line under the toolbar while a page is loading.
		float lineY = top + button + ImGui.GetStyle().ItemSpacing.Y / 2 + 1;
		float x0 = ImGui.GetWindowPos().X + ImGui.GetStyle().WindowPadding.X;
		if (_isLoading)
		{
			float t = (float)(ImGui.GetTime() % 1.2) / 1.2f;
			float len = width * 0.3f;
			float start = x0 + (width + len) * t - len;
			draw.AddRectFilled(new Vector2(MathF.Max(start, x0), lineY), new Vector2(MathF.Min(start + len, x0 + width), lineY + 2),
				ImGui.GetColorU32(accent));
		}
		else
		{
			draw.AddRectFilled(new Vector2(x0, lineY), new Vector2(x0 + width, lineY + 1), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.08f)));
		}

		ImGui.Dummy(new Vector2(0, 2));
	}

	private static bool NavButton(string id, FontAwesomeIcon icon, bool enabled, float size)
	{
		ImGui.BeginDisabled(!enabled);
		ImGui.PushFont(UiBuilder.IconFont);
		bool clicked = ImGui.Button($"{icon.ToIconString()}##{id}", new Vector2(size, size));
		ImGui.PopFont();
		ImGui.EndDisabled();
		return clicked;
	}

	/// <summary>Turns what was typed in the address bar into something the browser can load: a full address, a bare domain, or a search.</summary>
	private static string ToUrl(string text)
	{
		text = text.Trim();
		if (text.Contains("://") || text.StartsWith("about:") || text.StartsWith("file:") || text.StartsWith("data:")) { return text; }

		bool looksLikeHost = !text.Contains(' ') && (text.Contains('.') || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));
		return looksLikeHost ? "https://" + text : "https://duckduckgo.com/?q=" + Uri.EscapeDataString(text);
	}

	private ImGuiWindowFlags GetWindowFlags()
	{
		ImGuiWindowFlags flags = ImGuiWindowFlags.None
		                         | ImGuiWindowFlags.NoTitleBar
		                         | ImGuiWindowFlags.NoCollapse
		                         | ImGuiWindowFlags.NoScrollbar
		                         | ImGuiWindowFlags.NoScrollWithMouse
		                         | ImGuiWindowFlags.NoBringToFrontOnFocus
		                         | ImGuiWindowFlags.NoFocusOnAppearing;

		// ClickThrough / fullscreen is implicitly locked
		bool locked = _overlayConfig.Locked || _overlayConfig.ClickThrough || _overlayConfig.Fullscreen;

		if (locked)
		{
			flags |= ImGuiWindowFlags.None
			         | ImGuiWindowFlags.NoMove
			         | ImGuiWindowFlags.NoResize
			         | ImGuiWindowFlags.NoBackground;
		}

		if (_overlayConfig.ClickThrough || (!_captureCursor && locked))
		{
			flags |= ImGuiWindowFlags.NoMouseInputs | ImGuiWindowFlags.NoNav;
		}

		// don't think user wants a background when they decrease opacity
		if (_overlayConfig.Opacity < 100f)
			flags |= ImGuiWindowFlags.NoBackground;

		return flags;
	}

	public void SetTexture(IntPtr handle)
	{
		_resizing = false;
		_hasRenderError = false;

		SharedTextureHandler? oldTextureHandler = _textureHandler;
		try
		{
			_textureHandler = new SharedTextureHandler(handle);
		}
		catch (Exception e) { _textureRenderException = e; }

		if (oldTextureHandler != null) { oldTextureHandler.Dispose(); }
	}

	private void HandleMouseEvent()
	{
		// Render proc won't be ready on first boot
		// Totally skip mouse handling for click through overlays, as well
		if (_renderProcess == null || _overlayConfig.ClickThrough) { return; }

		ImGuiIOPtr io = ImGui.GetIO();
		Vector2 windowPos = ImGui.GetWindowPos();
		Vector2 mousePos = io.MousePos - _pageOrigin;

		// Generally we want to use IsWindowHovered for hit checking, as it takes z-stacking into account -
		// but when cursor isn't being actively captured, imgui will always return false - so fall back
		// so a slightly more naive hover check, just to maintain a bit of flood prevention.
		// TODO: Need to test how this will handle overlaps... fully transparent _shouldn't_ be accepting
		//       clicks so shouuulllddd beee fineee???
		bool hovered = (!_captureCursor || ImGui.IsWindowHovered())
		               && ImGui.IsMouseHoveringRect(_pageOrigin, _pageOrigin + _size);

		// manage focus
		MouseButton down = EncodeMouseButtons(io.MouseClicked);
		MouseButton double_ = EncodeMouseButtons(io.MouseDoubleClicked);
		MouseButton up = EncodeMouseButtons(io.MouseReleased);
		float wheelX = io.MouseWheelH;
		float wheelY = io.MouseWheel;
		if (down.HasFlag(MouseButton.Primary) || down.HasFlag(MouseButton.Secondary) || down.HasFlag(MouseButton.Tertiary))
		{
			_windowFocused = _mouseInWindow;
		}

		// If the cursor is outside the window, send a final mouse leave then noop
		if (!hovered)
		{
			if (_mouseInWindow)
			{
				_mouseInWindow = false;
				_ = _renderProcess.Rpc?.MouseButton(new MouseButtonMessage() {Guid = RenderGuid.ToByteArray(), X = (int)mousePos.X, Y = (int)mousePos.Y, Leaving = true});
			}

			return;
		}

		_mouseInWindow = true;

		ImGui.SetMouseCursor(_cursor);

		// The side buttons of a mouse go back and forward, like in any browser.
		if (ShowToolbar)
		{
			if (down.HasFlag(MouseButton.Fourth)) { Command(NavCommand.Back); }

			if (down.HasFlag(MouseButton.Fifth)) { Command(NavCommand.Forward); }
		}

		// If the event boils down to no change, bail before sending
		if (io.MouseDelta == Vector2.Zero && down == MouseButton.None && double_ == MouseButton.None && up == MouseButton.None && wheelX == 0 && wheelY == 0)
		{
			return;
		}

		InputModifier modifier = InputModifier.None;
		if (io.KeyShift) { modifier |= InputModifier.Shift; }

		if (io.KeyCtrl) { modifier |= InputModifier.Control; }

		if (io.KeyAlt) { modifier |= InputModifier.Alt; }

		// TODO: Either this or the entire handler function should be asynchronous so we're not blocking the entire draw thread
		_ = _renderProcess.Rpc?.MouseButton(new MouseButtonMessage()
		{
			Guid = RenderGuid.ToByteArray(),
			X = mousePos.X,
			Y = mousePos.Y,
			Down = down,
			Double = double_,
			Up = up,
			WheelX = wheelX,
			WheelY = wheelY,
			Modifier = modifier
		});
	}

	private void HandleWindowSize()
	{
		Vector2 currentSize = ImGui.GetContentRegionAvail();
		if (currentSize == _size || _resizing) { return; }

		if (_size == Vector2.Zero)
		{
			_ = _renderProcess.Rpc?.NewOverlay(new NewOverlayMessage()
			{
				Guid = RenderGuid.ToByteArray(),
				Id = _overlayConfig.Name,
				Url = _overlayConfig.Url,
				Width = (int)currentSize.X,
				Height = (int)currentSize.Y,
				Zoom = _overlayConfig.Zoom,
				Framerate = _overlayConfig.Framerate,
				Muted = _overlayConfig.Muted,
				CustomCss = _overlayConfig.CustomCss
			});
		}
		else
		{
			_ = _renderProcess.Rpc?.ResizeOverlay(RenderGuid, (int)currentSize.X, (int)currentSize.Y);
		}

		_resizing = true;
		_size = currentSize;
	}

	#region serde

	private MouseButton EncodeMouseButtons(Span<bool> buttons)
	{
		MouseButton result = MouseButton.None;
		if (buttons[0]) { result |= MouseButton.Primary; }

		if (buttons[1]) { result |= MouseButton.Secondary; }

		if (buttons[2]) { result |= MouseButton.Tertiary; }

		if (buttons[3]) { result |= MouseButton.Fourth; }

		if (buttons[4]) { result |= MouseButton.Fifth; }

		return result;
	}

	private ImGuiMouseCursor DecodeCursor(Cursor cursor)
	{
		// ngl kinda disappointed at the lack of options here
		switch (cursor)
		{
			case Cursor.Default: return ImGuiMouseCursor.Arrow;
			case Cursor.None: return ImGuiMouseCursor.None;
			case Cursor.Pointer: return ImGuiMouseCursor.Hand;

			case Cursor.Text:
			case Cursor.VerticalText:
				return ImGuiMouseCursor.TextInput;

			case Cursor.NResize:
			case Cursor.SResize:
			case Cursor.NsResize:
				return ImGuiMouseCursor.ResizeNs;

			case Cursor.EResize:
			case Cursor.WResize:
			case Cursor.EwResize:
				return ImGuiMouseCursor.ResizeEw;

			case Cursor.NeResize:
			case Cursor.SwResize:
			case Cursor.NeswResize:
				return ImGuiMouseCursor.ResizeNesw;

			case Cursor.NwResize:
			case Cursor.SeResize:
			case Cursor.NwseResize:
				return ImGuiMouseCursor.ResizeNwse;
		}

		return ImGuiMouseCursor.Arrow;
	}

	private bool HiddenByCombatFlags()
	{
		if (!_overlayConfig.HideOutOfCombat)
		{
			return false;
		}

		if (Services.ObjectTable.LocalPlayer == null)
		{
			return true;
		}

		if (Services.ObjectTable.LocalPlayer.StatusFlags.HasFlag(StatusFlags.InCombat))
		{
			_timeLastInCombat = DateTimeOffset.Now.ToUnixTimeMilliseconds();
			return false;
		}

		if (!Services.ObjectTable.LocalPlayer.StatusFlags.HasFlag(StatusFlags.InCombat) && _overlayConfig.HideDelay > 0)
		{
			return DateTimeOffset.Now.ToUnixTimeMilliseconds() >= _timeLastInCombat + (_overlayConfig.HideDelay * 1000);
		}

		return true;
	}

	#endregion
}