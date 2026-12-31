using Browsingway.Common.Ipc;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace Browsingway;

/// <summary>One page of an overlay. Each tab is its own browser in the renderer, with its own texture.</summary>
internal class Tab(Guid guid, string url)
{
	public readonly Guid Guid = guid;

	/// <summary>Where the tab starts, used when its browser is created.</summary>
	public string Url = url;

	public Vector2 Size;
	public bool Resizing;
	public bool HasRenderError;
	public SharedTextureHandler? Texture;
	public Exception? RenderException;
	public bool CaptureCursor;
	public ImGuiMouseCursor Cursor;

	// as last reported by the renderer
	public string PageUrl = url;
	public string Title = "";

	/// <summary>Whether the renderer was last told this tab is on screen.</summary>
	public bool SentVisible = true;

	/// <summary>Whether the renderer was last told this tab has focus.</summary>
	public bool SentFocus;
	public bool CanGoBack;
	public bool CanGoForward;
	public bool IsLoading;

	public string Label
	{
		get
		{
			string text = Title.Length > 0 ? Title
				: Uri.TryCreate(PageUrl, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host
				: "New tab";
			return text.Length > 24 ? text[..23] + "…" : text;
		}
	}
}

internal class Overlay : IDisposable
{
	private readonly InlayConfiguration _overlayConfig;

	private readonly RenderProcess _renderProcess;
	private bool _mouseInWindow;

	private bool _windowFocused;
	private long _timeLastInCombat;
	private ISharedImmediateTexture? _texErrorIcon;

	private readonly Action _requestSave;
	private readonly Configuration _config;
	private bool _suggestionsHovered;

	// find in page
	private bool _findOpen;
	private bool _focusFind;
	private volatile bool _findActive;
	private string _findText = "";
	private int _findCount;
	private int _findIndex;
	private readonly List<Tab> _tabs = [];
	private int _active;
	private Tab? _restoring; // the tab that was open last time, until the tab bar shows it
	private Tab? _selectRequest;

	private Tab Current => _tabs[Math.Clamp(_active, 0, _tabs.Count - 1)];

	// toolbar
	private string _address = "";
	private volatile bool _addressActive;
	private volatile bool _focusAddress;
	private Vector2 _pageOrigin;

	public Overlay(RenderProcess renderProcess, InlayConfiguration overlayConfig, string pluginDir, Action requestSave, Configuration config)
	{
		_requestSave = requestSave;
		_config = config;
		_renderProcess = renderProcess;
		// TODO: handle that the correct way
		_renderProcess.Crashed += (_, _) =>
		{
			foreach (Tab tab in _tabs)
			{
				tab.Size = Vector2.Zero;
				tab.HasRenderError = true;
			}
		};

		_overlayConfig = overlayConfig;
		foreach (string saved in overlayConfig.Tabs.Where(url => url.Length > 0))
		{
			_tabs.Add(new Tab(_tabs.Count == 0 ? overlayConfig.Guid : Guid.NewGuid(), saved));
		}

		if (_tabs.Count == 0) { _tabs.Add(new Tab(overlayConfig.Guid, overlayConfig.Url)); }

		_active = Math.Clamp(overlayConfig.ActiveTab, 0, _tabs.Count - 1);
		_restoring = Current;
		_texErrorIcon = Services.TextureProvider.GetFromFile(Path.Combine(pluginDir, "dead.png"));
	}

	public bool OwnsTab(Guid tab) => _tabs.Any(t => t.Guid == tab);

	private Tab? FindTab(Guid tab) => _tabs.FirstOrDefault(t => t.Guid == tab);

	public void Dispose()
	{
		foreach (Tab tab in _tabs)
		{
			tab.Texture?.Dispose();
			_ = _renderProcess.Rpc?.RemoveOverlay(tab.Guid);
		}
	}

	public void Navigate(string newUrl)
	{
		Current.Url = newUrl;
		_ = _renderProcess.Rpc?.Navigate(Current.Guid, newUrl);
	}

	public void SetNavState(Guid id, string url, string title, bool canGoBack, bool canGoForward, bool isLoading)
	{
		if (FindTab(id) is not { } tab) { return; }

		tab.PageUrl = url;
		if (url.Length > 0) { tab.Url = url; }

		tab.Title = title;
		tab.CanGoBack = canGoBack;
		tab.CanGoForward = canGoForward;
		tab.IsLoading = isLoading;
		Persist();
		if (!isLoading) { RecordVisit(url, title); }
	}

	private static bool IsWebAddress(string url) => url.StartsWith("http://") || url.StartsWith("https://");

	private void RecordVisit(string url, string title)
	{
		if (!IsWebAddress(url)) { return; }

		HistoryEntry? entry = _config.History.FirstOrDefault(h => h.Url == url);
		if (entry is null)
		{
			entry = new HistoryEntry { Url = url };
		}
		else if (entry.Title == title && DateTime.UtcNow - entry.LastVisit < TimeSpan.FromMinutes(1))
		{
			return;
		}
		else
		{
			_config.History.Remove(entry);
		}

		entry.Title = title.Length > 0 ? title : entry.Title;
		entry.LastVisit = DateTime.UtcNow;
		_config.History.Insert(0, entry);
		if (_config.History.Count > 300) { _config.History.RemoveRange(300, _config.History.Count - 300); }

		_requestSave();
	}

	private Bookmark? BookmarkFor(string url) => _config.Bookmarks.FirstOrDefault(b => b.Url == url);

	private void ToggleBookmark()
	{
		string url = Current.PageUrl;
		if (!IsWebAddress(url)) { return; }

		if (BookmarkFor(url) is { } existing)
		{
			_config.Bookmarks.Remove(existing);
		}
		else
		{
			_config.Bookmarks.Add(new Bookmark { Url = url, Title = Current.Title.Length > 0 ? Current.Title : url });
		}

		_requestSave();
	}

	/// <summary>Remembers the open tabs in the settings, so they come back after a restart.</summary>
	private void Persist()
	{
		List<string> urls = _tabs.Select(t => t.Url).ToList();
		int active = Math.Clamp(_active, 0, urls.Count - 1);
		if (urls.SequenceEqual(_overlayConfig.Tabs) && active == _overlayConfig.ActiveTab) { return; }

		_overlayConfig.Tabs = urls;
		_overlayConfig.ActiveTab = active;
		_requestSave();
	}

	/// <summary>Tells the renderer which tabs are on screen, so the others stop painting.</summary>
	private void UpdateVisibility(bool overlayShown)
	{
		foreach (Tab tab in _tabs)
		{
			bool visible = overlayShown && tab == Current;
			if (tab.SentVisible != visible)
			{
				tab.SentVisible = visible;
				_ = _renderProcess.Rpc?.Visibility(tab.Guid, visible);
			}

			// The page has focus while the pointer is over it or after it was clicked, so sites see it as the active window.
			bool focused = visible && (_mouseInWindow || _windowFocused) && !_addressActive && !_findActive;
			if (tab.SentFocus != focused && tab.Size != Vector2.Zero)
			{
				tab.SentFocus = focused;
				_ = _renderProcess.Rpc?.Focus(tab.Guid, focused);
			}
		}
	}

	/// <summary>Opens an address or a search: in the current tab when it is empty, otherwise in a new tab.</summary>
	public void Open(string text)
	{
		string url = ToUrl(text);
		if (Current.PageUrl is "" or "about:blank") { Navigate(url); }
		else { AddTab(url, false); }
	}

	public void SetFindResult(Guid id, int count, int active)
	{
		if (FindTab(id) != Current) { return; }

		_findCount = count;
		_findIndex = active;
	}

	private void Find(bool forward, bool findNext)
	{
		_findCount = 0;
		_findIndex = 0;
		_ = _renderProcess.Rpc?.Find(Current.Guid, _findText, forward, findNext, false);
	}

	private void CloseFind()
	{
		_findOpen = false;
		_findActive = false;
		_ = _renderProcess.Rpc?.Find(Current.Guid, "", true, false, true);
	}

	private void ChangeZoom(float delta)
	{
		_overlayConfig.Zoom = delta == 0 ? 100f : Math.Clamp(_overlayConfig.Zoom + delta, 25f, 500f);
		Zoom(_overlayConfig.Zoom);
		_requestSave();
	}

	/// <summary>A page asked for a new window: it opens as a tab next to the others.</summary>
	public void OpenTab(string url) => AddTab(url, false);

	private void AddTab(string url, bool focusAddress)
	{
		var tab = new Tab(Guid.NewGuid(), url);
		_tabs.Add(tab);
		Persist();
		_selectRequest = tab;
		_focusAddress = focusAddress;
	}

	private void CloseTab(Tab tab)
	{
		if (_tabs.Count <= 1) { return; }

		int index = _tabs.IndexOf(tab);
		bool wasActive = Current == tab;
		_tabs.Remove(tab);
		tab.Texture?.Dispose();
		_ = _renderProcess.Rpc?.RemoveOverlay(tab.Guid);
		_active = wasActive ? Math.Clamp(index - 1, 0, _tabs.Count - 1) : _tabs.IndexOf(Current);
		_selectRequest = Current;
		Persist();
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

		if (ctrl && key == VirtualKey.F)
		{
			_findOpen = true;
			_focusFind = true;
			_windowFocused = false;
			return true;
		}

		if (ctrl && (key == VirtualKey.OemPlus || key == VirtualKey.Add)) { ChangeZoom(10); return true; }

		if (ctrl && (key == VirtualKey.OemMinus || key == VirtualKey.Subtract)) { ChangeZoom(-10); return true; }

		if (ctrl && key == VirtualKey.Zero) { ChangeZoom(0); return true; }

		if (ctrl && key == VirtualKey.T)
		{
			AddTab("about:blank", true);
			_windowFocused = false;
			return true;
		}

		if (ctrl && key == VirtualKey.W)
		{
			CloseTab(Current);
			return true;
		}

		if (ctrl && key == VirtualKey.Tab && _tabs.Count > 1)
		{
			int step = NativeMethods.IsKeyDown(VirtualKey.Shift) ? -1 : 1;
			_selectRequest = _tabs[(_active + step + _tabs.Count) % _tabs.Count];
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
		_ = _renderProcess.Rpc?.NavCommand(Current.Guid, command);
	}

	public void InjectUserCss(string css)
	{
		foreach (Tab tab in _tabs) { _ = _renderProcess.Rpc?.InjectUserCss(tab.Guid, css); }
	}

	public void Zoom(float zoom)
	{
		foreach (Tab tab in _tabs) { _ = _renderProcess.Rpc?.Zoom(tab.Guid, zoom); }
	}

	public void Mute(bool mute)
	{
		foreach (Tab tab in _tabs) { _ = _renderProcess.Rpc?.Mute(tab.Guid, mute); }
	}

	public void Debug()
	{
		_ = _renderProcess.Rpc?.Debug(Current.Guid);
	}

	public void SetCursor(Guid id, Cursor cursor)
	{
		if (FindTab(id) is not { } tab) { return; }

		tab.CaptureCursor = cursor != Cursor.BrowsingwayNoCapture;
		tab.Cursor = DecodeCursor(cursor);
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
		if (!_windowFocused || _overlayConfig.TypeThrough || _addressActive || _findActive) { return (false, 0); }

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

		_ = _renderProcess.Rpc?.KeyEvent(Current.Guid, (int)msg, (int)wParam, (int)lParam);

		// We've handled the input, signal. For these message types, `0` signals a capture.
		return (true, 0);
	}

	public void Render()
	{
		if (_overlayConfig.Hidden || _overlayConfig.Disabled || HiddenByCombatFlags() ||
		    (_overlayConfig.HideInPvP && Services.ClientState.IsPvP))
		{
			_mouseInWindow = false;
			UpdateVisibility(false);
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

			if (Current.Size.X != fsSize.X || Current.Size.Y != fsSize.Y)
			{
				ImGui.SetWindowSize(fsSize, ImGuiCond.Always);
			}
		}

		if (ShowToolbar)
		{
			DrawTabs();
			DrawToolbar();
			if (_findOpen) { DrawFindBar(); }
		}

		Persist();
		UpdateVisibility(true);
		_pageOrigin = ImGui.GetCursorScreenPos();
		HandleWindowSize();

		// TODO: Browsingway.Renderer can take some time to spin up properly, should add a loading state.
		if (Current.Texture != null && !Current.HasRenderError)
		{
			HandleMouseEvent();

			ImGui.PushStyleVar(ImGuiStyleVar.Alpha, _overlayConfig.Opacity / 100f);
			Current.Texture.Render();
			ImGui.PopStyleVar();
		}
		else
		{
			if (_texErrorIcon is not null)
			{
				float lineHeight = ImGui.GetTextLineHeight();
				float size = float.Min(Current.Size.X - lineHeight * 3, Current.Size.Y - lineHeight * 3);
				ImGui.NewLine();
				ImGuiHelpers.CenterCursorFor(size);
				ImGui.Image(_texErrorIcon.GetWrapOrEmpty().Handle, new Vector2(size, size));

				ImGui.PushStyleColor(ImGuiCol.Text, 0xFF0000FF);
				if (Current.RenderException is not null)
				{
					ImGuiHelpers.CenteredText("An error occured while building the browser overlay texture:");
					ImGuiHelpers.CenteredText(Current.RenderException.ToString());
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

		if (NavButton("back", FontAwesomeIcon.ArrowLeft, Current.CanGoBack, button)) { Command(NavCommand.Back); }

		ImGui.SameLine(0, gap / 2);
		if (NavButton("forward", FontAwesomeIcon.ArrowRight, Current.CanGoForward, button)) { Command(NavCommand.Forward); }

		ImGui.SameLine(0, gap / 2);
		if (NavButton("reload", Current.IsLoading ? FontAwesomeIcon.Times : FontAwesomeIcon.Redo, true, button))
		{
			Command(Current.IsLoading ? NavCommand.Stop : (ImGui.GetIO().KeyShift ? NavCommand.HardReload : NavCommand.Reload));
		}

		ImGui.PopStyleColor(3);

		// The address bar fills the rest of the row. While it is not being edited it shows the page's real address.
		ImGui.SameLine(0, gap);
		ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - (button + gap / 2) * 3 - gap);
		if (!_addressActive) { _address = Current.PageUrl == "about:blank" ? "" : Current.PageUrl; }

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

		if (ImGui.IsItemHovered() && Current.Title.Length > 0 && !active) { ImGui.SetTooltip(Current.Title); }

		Vector2 inputMin = ImGui.GetItemRectMin();
		Vector2 inputMax = ImGui.GetItemRectMax();
		DrawSuggestions(inputMin, inputMax, active);

		// Star the page, and open the list of starred pages.
		ImGui.PushStyleColor(ImGuiCol.Button, 0);
		ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.12f));
		ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.2f));
		bool starred = BookmarkFor(Current.PageUrl) is not null;
		ImGui.SameLine(0, gap / 2);
		if (starred) { ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.8f, 0.25f, 1f)); }

		if (NavButton("star", FontAwesomeIcon.Star, IsWebAddress(Current.PageUrl), button)) { ToggleBookmark(); }

		if (starred) { ImGui.PopStyleColor(); }

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip(starred ? "Remove bookmark" : "Bookmark this page"); }

		ImGui.SameLine(0, gap / 2);
		if (NavButton("bookmarks", FontAwesomeIcon.Bookmark, true, button)) { ImGui.OpenPopup("##bookmarks"); }

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Bookmarks"); }

		DrawBookmarkList();

		// Hides the window. /browser brings it back, with its tabs as they were.
		ImGui.SameLine(0, gap / 2);
		if (NavButton("close", FontAwesomeIcon.Times, true, button))
		{
			_overlayConfig.Hidden = true;
			_requestSave();
		}

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Close the browser (type /browser to open it again)"); }

		ImGui.PopStyleColor(3);

		ImGui.PopStyleVar();

		// Thin progress line under the toolbar while a page is loading.
		float lineY = top + button + ImGui.GetStyle().ItemSpacing.Y / 2 + 1;
		float x0 = ImGui.GetWindowPos().X + ImGui.GetStyle().WindowPadding.X;
		if (Current.IsLoading)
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

	private void DrawFindBar()
	{
		float button = ImGui.GetFrameHeight();
		if (_focusFind)
		{
			_focusFind = false;
			ImGui.SetKeyboardFocusHere();
		}

		ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0f, 0f, 0f, 0.35f));
		ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, button / 2);
		ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - button * 3 - 90f));
		bool changed = ImGui.InputTextWithHint("##find", "Find in page", ref _findText, 256, ImGuiInputTextFlags.EnterReturnsTrue);
		ImGui.PopStyleVar();
		ImGui.PopStyleColor();
		bool active = ImGui.IsItemActive();
		if (active && !_findActive) { _windowFocused = false; }

		_findActive = active;
		if (active && ImGui.IsKeyPressed(ImGuiKey.Escape)) { CloseFind(); return; }

		// Typing searches from the start; Enter steps to the next match, Shift+Enter to the one before.
		if (changed && _findText.Length > 0) { Find(!ImGui.GetIO().KeyShift, true); }
		else if (ImGui.IsItemEdited()) { Find(true, false); }

		ImGui.SameLine();
		ImGui.TextDisabled(_findText.Length == 0 ? "" : _findCount == 0 ? "No matches" : $"{_findIndex} of {_findCount}");

		ImGui.PushStyleColor(ImGuiCol.Button, 0);
		ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.12f));
		ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.2f));
		ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - button * 3 - ImGui.GetStyle().ItemSpacing.X * 2);
		if (NavButton("findprev", FontAwesomeIcon.ArrowUp, _findText.Length > 0, button)) { Find(false, true); }

		ImGui.SameLine();
		if (NavButton("findnext", FontAwesomeIcon.ArrowDown, _findText.Length > 0, button)) { Find(true, true); }

		ImGui.SameLine();
		if (NavButton("findclose", FontAwesomeIcon.Times, true, button)) { CloseFind(); }

		ImGui.PopStyleColor(3);
	}

	private string _bookmarkSearch = "";

	private void DrawBookmarkList()
	{
		ImGui.SetNextWindowSizeConstraints(new Vector2(260, 0), new Vector2(520, 560));
		if (!ImGui.BeginPopup("##bookmarks")) { return; }

		if (_config.Bookmarks.Count == 0)
		{
			ImGui.TextDisabled("No bookmarks yet. Star a page to keep it here,");
			ImGui.TextDisabled("or type /browser import to bring them in from Chrome.");
		}
		else
		{
			ImGui.SetNextItemWidth(-1);
			ImGui.InputTextWithHint("##bmsearch", "Search bookmarks", ref _bookmarkSearch, 128);
			ImGui.Separator();
			Bookmark? removing = null;
			string query = _bookmarkSearch.Trim();
			if (query.Length > 0)
			{
				foreach (Bookmark bookmark in _config.Bookmarks
					         .Where(b => b.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || b.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
					         .Take(40))
				{
					DrawBookmark(bookmark, ref removing);
				}
			}
			else
			{
				DrawBookmarkFolder("", ref removing);
			}

			if (removing is not null)
			{
				_config.Bookmarks.Remove(removing);
				_requestSave();
			}
		}

		ImGui.EndPopup();
	}

	/// <summary>One level of the bookmark tree: folders become sub-menus, then the pages directly inside.</summary>
	private void DrawBookmarkFolder(string path, ref Bookmark? removing)
	{
		string prefix = path.Length == 0 ? "" : path + "/";
		IEnumerable<string> folders = _config.Bookmarks
			.Where(b => b.Folder.Length > 0 && (path.Length == 0 || b.Folder.StartsWith(prefix)))
			.Select(b => b.Folder[prefix.Length..].Split('/')[0])
			.Where(name => name.Length > 0)
			.Distinct();
		foreach (string name in folders)
		{
			if (!ImGui.BeginMenu($"{name}###{prefix}{name}")) { continue; }

			DrawBookmarkFolder(prefix + name, ref removing);
			ImGui.EndMenu();
		}

		foreach (Bookmark bookmark in _config.Bookmarks.Where(b => b.Folder == path)) { DrawBookmark(bookmark, ref removing); }
	}

	private void DrawBookmark(Bookmark bookmark, ref Bookmark? removing)
	{
		ImGui.PushID(bookmark.Folder + bookmark.Url);
		if (ImGui.Selectable(bookmark.Title.Length > 60 ? bookmark.Title[..59] + "…" : bookmark.Title))
		{
			Navigate(bookmark.Url);
			ImGui.CloseCurrentPopup();
		}

		if (ImGui.IsItemHovered())
		{
			ImGui.SetTooltip($"{bookmark.Url}\nRight-click to remove");
			if (ImGui.IsMouseClicked(ImGuiMouseButton.Right)) { removing = bookmark; }
		}

		ImGui.PopID();
	}

	/// <summary>While typing in the address bar, lists matching bookmarks and visited pages underneath it.</summary>
	private void DrawSuggestions(Vector2 inputMin, Vector2 inputMax, bool typing)
	{
		string query = _address.Trim();
		if ((!typing && !_suggestionsHovered) || query.Length == 0 || query == Current.PageUrl)
		{
			_suggestionsHovered = false;
			return;
		}

		var matches = _config.Bookmarks.Select(b => (b.Title, b.Url, Starred: true))
			.Concat(_config.History.Select(h => (h.Title, h.Url, Starred: false)))
			.Where(m => m.Url.Contains(query, StringComparison.OrdinalIgnoreCase) || m.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
			.DistinctBy(m => m.Url)
			.Take(7)
			.ToList();
		if (matches.Count == 0)
		{
			_suggestionsHovered = false;
			return;
		}

		ImGui.SetNextWindowPos(new Vector2(inputMin.X, inputMax.Y + 2));
		ImGui.SetNextWindowSize(new Vector2(inputMax.X - inputMin.X, 0));
		ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
		const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize
		                               | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollbar
		                               | ImGuiWindowFlags.AlwaysAutoResize;
		string? chosen = null;
		if (ImGui.Begin($"##suggestions{_overlayConfig.Guid}", flags))
		{
			foreach (var match in matches)
			{
				ImGui.PushID(match.Url);
				string title = match.Title.Length > 0 ? match.Title : match.Url;
				if (ImGui.Selectable(title.Length > 50 ? title[..49] + "…" : title)) { chosen = match.Url; }

				ImGui.PopID();
			}

			_suggestionsHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
		}

		ImGui.End();
		ImGui.PopStyleVar();
		if (chosen is not null)
		{
			_suggestionsHovered = false;
			Navigate(chosen);
		}
	}

	private void DrawTabs()
	{
		ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 7f);
		ImGui.PushStyleColor(ImGuiCol.Tab, new Vector4(1f, 1f, 1f, 0.05f));
		ImGui.PushStyleColor(ImGuiCol.TabHovered, new Vector4(0.35f, 0.62f, 1f, 0.55f));
		ImGui.PushStyleColor(ImGuiCol.TabActive, new Vector4(0.35f, 0.62f, 1f, 0.4f));
		Tab? closing = null;
		if (ImGui.BeginTabBar($"tabs##{_overlayConfig.Guid}", ImGuiTabBarFlags.AutoSelectNewTabs | ImGuiTabBarFlags.FittingPolicyScroll))
		{
			if (ImGui.TabItemButton("+##newtab", ImGuiTabItemFlags.Trailing | ImGuiTabItemFlags.NoTooltip))
			{
				AddTab("about:blank", true);
				_windowFocused = false;
			}

			for (int i = 0; i < _tabs.Count; i++)
			{
				Tab tab = _tabs[i];
				ImGuiTabItemFlags flags = ImGuiTabItemFlags.NoPushId;
				if (_selectRequest is not null) { _restoring = null; }
				if (_selectRequest == tab || _restoring == tab)
				{
					flags |= ImGuiTabItemFlags.SetSelected;
					_selectRequest = null;
				}

				bool open = true;
				string label = $"{tab.Label}###{tab.Guid}";
				bool shown = _tabs.Count > 1 ? ImGui.BeginTabItem(label, ref open, flags) : ImGui.BeginTabItem(label, flags);
				if (shown)
				{
					// A new tab bar opens on its first tab, which must not replace the remembered one.
					if (_restoring == tab) { _restoring = null; }
					if (_restoring is null) { _active = i; }
					ImGui.EndTabItem();
				}

				if (ImGui.IsItemClicked(ImGuiMouseButton.Middle) || !open) { closing = tab; }
			}

			ImGui.EndTabBar();
		}

		ImGui.PopStyleColor(3);
		ImGui.PopStyleVar();
		if (closing is not null)
		{
			_restoring = null;
			CloseTab(closing);
		}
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
	public static string ToUrl(string text)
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

		if (_overlayConfig.ClickThrough || (!Current.CaptureCursor && locked))
		{
			flags |= ImGuiWindowFlags.NoMouseInputs | ImGuiWindowFlags.NoNav;
		}

		// don't think user wants a background when they decrease opacity
		if (_overlayConfig.Opacity < 100f)
			flags |= ImGuiWindowFlags.NoBackground;

		return flags;
	}

	public void SetTexture(Guid id, IntPtr handle)
	{
		if (FindTab(id) is not { } tab) { return; }

		tab.Resizing = false;
		tab.HasRenderError = false;

		SharedTextureHandler? oldTextureHandler = tab.Texture;
		try
		{
			tab.Texture = new SharedTextureHandler(handle);
		}
		catch (Exception e) { tab.RenderException = e; }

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
		bool hovered = (!Current.CaptureCursor || ImGui.IsWindowHovered())
		               && ImGui.IsMouseHoveringRect(_pageOrigin, _pageOrigin + Current.Size);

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
				_ = _renderProcess.Rpc?.MouseButton(new MouseButtonMessage() {Guid = Current.Guid.ToByteArray(), X = (int)mousePos.X, Y = (int)mousePos.Y, Leaving = true});
			}

			return;
		}

		_mouseInWindow = true;

		ImGui.SetMouseCursor(Current.Cursor);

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
			Guid = Current.Guid.ToByteArray(),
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
		if (currentSize == Current.Size || Current.Resizing) { return; }

		if (Current.Size == Vector2.Zero)
		{
			_ = _renderProcess.Rpc?.NewOverlay(new NewOverlayMessage()
			{
				Guid = Current.Guid.ToByteArray(),
				Id = _overlayConfig.Name,
				Url = Current.Url,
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
			_ = _renderProcess.Rpc?.ResizeOverlay(Current.Guid, (int)currentSize.X, (int)currentSize.Y);
		}

		Current.Resizing = true;
		Current.Size = currentSize;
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