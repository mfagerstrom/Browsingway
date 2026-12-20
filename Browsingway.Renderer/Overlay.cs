using Browsingway.Common.Ipc;
using CefSharp;
using CefSharp.OffScreen;
using CefSharp.Structs;
using BrowserSettings = CefSharp.BrowserSettings;
using RequestContext = CefSharp.RequestContext;
using RequestContextSettings = CefSharp.RequestContextSettings;
using Size = System.Drawing.Size;
using WindowInfo = CefSharp.WindowInfo;

namespace Browsingway.Renderer;

internal class Overlay : IDisposable
{
	private readonly string _id;
	private readonly int _framerate;
	public readonly TextureRenderHandler RenderHandler;
	private ChromiumWebBrowser? _browser;
	private string _url;
	private float _zoom;
	private bool _muted;
	private string _customCss;
	private string _title = "";

	/// <summary>Raised when the address, title, loading state or history changes.</summary>
	public event Action<NavStateMessage>? NavStateChanged;

	/// <summary>Raised when the page asks for a new window, with the address it wants.</summary>
	public event Action<string>? NewWindowRequested;

	/// <summary>Raised with the number of matches and the selected one while finding text on the page.</summary>
	public event Action<int, int>? FindResult;

	/// <summary>Raised with the file name, its full path and 0 when a download starts, 1 when it finishes or 2 when it fails.</summary>
	public event Action<string, string, int>? DownloadChanged;

	public Overlay(string id, string url, float zoom, bool muted, int framerate, string customCss,
		TextureRenderHandler renderHandler)
	{
		_id = id;
		_url = url;
		_zoom = zoom;
		_framerate = framerate;
		_muted = muted;
		_customCss = customCss;
		RenderHandler = renderHandler;
	}

	public void Dispose()
	{
		RenderHandler.Dispose();

		if (_browser is not null)
		{
			_browser.RenderHandler = null;
			_browser.Dispose();
		}
	}

	public void Initialise()
	{
		var rc = new RequestContext(ContextFor(_id)); // shares storage with the overlay's other tabs, and disposing it leaves them alone

		_browser = new ChromiumWebBrowser(_url, automaticallyCreateBrowser: false, requestContext: rc);
		_browser.RenderHandler = RenderHandler;
		_browser.MenuHandler = new CefMenuHandler();
		_browser.DownloadHandler = new DownloadHandler((name, path, state) => DownloadChanged?.Invoke(name, path, state));
		_browser.FindHandler = new FindResultHandler((count, active) => FindResult?.Invoke(count, active));
		_browser.LifeSpanHandler = new PopupHandler(url => NewWindowRequested?.Invoke(url));
		Rect size = RenderHandler.GetViewRect();

		// General _browser config
		WindowInfo windowInfo = new() {Width = size.Width, Height = size.Height};
		windowInfo.SetAsWindowless(IntPtr.Zero);

		// WindowInfo gets ignored sometimes, be super sure:
		_browser.BrowserInitialized += (_, _) =>
		{
			_browser.Size = new Size(size.Width, size.Height);
			Mute(_muted);
		};

		_browser.AddressChanged += (_, _) => PublishNavState();
		_browser.TitleChanged += (_, args) =>
		{
			_title = args.Title ?? "";
			PublishNavState();
		};
		_browser.LoadingStateChanged += (_, args) =>
		{
			PublishNavState();
			if (!args.IsLoading)
			{
				_browser.SetZoomLevel(ScaleZoomLevel(_zoom));
				InjectUserCss(_customCss);
			}
		};

		BrowserSettings browserSettings = new() {WindowlessFrameRate = _framerate};

		// Ready, boot up the _browser
		_browser.CreateBrowser(windowInfo, browserSettings);

		browserSettings.Dispose();
		windowInfo.Dispose();
	}

	// All tabs of one overlay share a request context, so they share logins and cookies.
	private static readonly Dictionary<string, RequestContext> Contexts = new();

	private static RequestContext ContextFor(string id)
	{
		lock (Contexts)
		{
			if (!Contexts.TryGetValue(id, out var context))
			{
				context = new RequestContext(new RequestContextSettings
				{
					CachePath = Path.Combine(CefHandler.RootCachePath, id),
					PersistSessionCookies = true
				});
				Contexts[id] = context;
			}

			return context;
		}
	}

	// Fonts that pages commonly list. Declaring them again with a unicode-range makes the browser use ours for those characters only,
	// and fall through to the page's next font for everything else.
	private static readonly string[] CommonFamilies =
	[
		"Arial", "Helvetica", "Helvetica Neue", "Segoe UI", "Roboto", "Noto Sans", "Open Sans", "Tahoma", "Verdana",
		"Segoe UI Emoji", "Apple Color Emoji", "Noto Color Emoji"
	];

	private const string EmojiRanges =
		"U+203C,U+2049,U+20E3,U+2194-21AA,U+231A-23FF,U+24C2,U+25AA-25FE,U+2600-27BF,U+2934-2935,U+2B05-2B55,U+3030,U+303D,U+3297,U+3299,"
		+ "U+FE0F,U+200D,U+1F000-1FAFF,U+E0020-E007F";

	// Characters that act as spaces but that no font has a glyph for, such as the Hangul filler many Discord channel names use.
	private const string BlankRanges =
		"U+00AD,U+115F-1160,U+17B4-17B5,U+180E,U+2000-200B,U+202F,U+205F,U+2060,U+2062-2064,U+2800,U+3000,U+3164,U+FFA0";

	// A tiny font whose only glyph is an empty space, for BlankRanges.
	private const string BlankFont = "AAEAAAAKAIAAAwAgT1MvMkWf0v0AAAEoAAAAYGNtYXDZq/3TAAABkAAAALZnbHlmAAAAAAAAAlAAAAABaGVhZC2wcdIAAACsAAAANmhoZWEDIgEvAAAA5AAAACRobXR4A1IAAAAAAYgAAAAIbG9jYQAAAAAAAAJIAAAABm1heHAAAwACAAABCAAAACBuYW1lJiV1rgAAAlQAAABgcG9zdG1nc80AAAK0AAAALAABAAAAAQAA15g/7F8PPPUAAwPoAAAAAOdNGHkAAAAA500YeQAAAAAAAAAAAAAAAwACAAAAAAAAAAEAAAMg/zgAAAH0AAAAAAAAAAEAAAAAAAAAAAAAAAAAAAACAAEAAAACAAAAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAAAAwGpAZAABQAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACQAAACABEAAAAHABAAAAAAPz8/PwAAAK3/oAMg/zgAAAMgAMgAAAAAAAAAAAAAAAAAAAAgAAAB9AAAAV4AAAAAAAIAAAADAAAAFAADAAEAAAAUAAQAogAAABoAEAADAAoArRFgF7UYDiALIC8gYCBkKAAwADFk/6D//wAAAK0RXxe0GA4gACAvIF8gYigAMAAxZP+g////VAAAAADn8wAA39IAAAAA2AHQAc6dAGEAAQAAABgAGgAAABoAAAAuADAAAAAAAAAAAAAAAAEAAQABAAEAAQABAAEAAQABAAEAAQABAAEAAQABAAEAAQABAAEAAQABAAAAAAAAAAAAAAAAAAAAAAAEADYAAQAAAAAAAQAHAAAAAQAAAAAAAgAHAAcAAwABBAkAAQAOAA4AAwABBAkAAgAOABxCV0JsYW5rUmVndWxhcgBCAFcAQgBsAGEAbgBrAFIAZQBnAHUAbABhAHIAAgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAABAgVibGFuaw==";

	/// <summary>
	/// Under Wine the browser has no good fallback fonts. Emoji come from Symbola when it is installed (it draws in one colour; the colour
	/// emoji font cannot be drawn under Wine and would come out empty), and space-like characters get an empty glyph instead of a box.
	/// </summary>
	private static readonly string FallbackFontCss = string.Concat(CommonFamilies.Select(family =>
		$"@font-face{{font-family:'{family}';src:local('Symbola');unicode-range:{EmojiRanges}}}"
		+ $"@font-face{{font-family:'{family}';src:url(data:font/ttf;base64,{BlankFont});unicode-range:{BlankRanges}}}")) + "\n";

	/// <summary>
	/// Removes emoji from the text of the page. Wine has no font that can draw them, so they would show as boxes (Discord channel names,
	/// for one). Emoji that a page draws as pictures are not text and are left alone. Space-like characters with no glyph become
	/// plain spaces, and a few separators that usually come out as boxes become ones every font has.
	/// </summary>
	private const string StripEmojiScript = @"(()=>{
if(window.__bwEmoji)return;window.__bwEmoji=true;
const emoji=/(?:[0-9#*]\uFE0F?\u20E3)|(?:\p{Emoji_Presentation}|\p{Extended_Pictographic}\uFE0F)(?:\uFE0F|[\u{1F3FB}-\u{1F3FF}]|\u20E3|[\u{E0020}-\u{E007F}]|\u200D(?:\p{Emoji_Presentation}|\p{Extended_Pictographic}))*/gu;
const blank=/[\u3164\u115F\u1160\uFFA0\u2800\u3000\u17B4\u17B5\u180E\u2000-\u200B\u202F\u205F]+/g;
const seps=/[\uFE31\uFE32\uFF5C]/g;
const dot=/\u30FB/g;
const skip=new Set(['SCRIPT','STYLE','TEXTAREA','INPUT','NOSCRIPT']);
function clean(node){
  if(node.nodeType!==3)return;
  const p=node.parentElement;
  if(!p||skip.has(p.tagName)||p.isContentEditable)return;
  const v=node.nodeValue;
  if(v.length===0)return;
  const n=v.replace(emoji,'').replace(blank,' ').replace(seps,'|').replace(dot,'\u00B7');
  if(n!==v)node.nodeValue=n;
}
function walk(root){
  if(root.nodeType===3){clean(root);return;}
  if(root.nodeType!==1&&root.nodeType!==9)return;
  const w=document.createTreeWalker(root,NodeFilter.SHOW_TEXT);
  let n;while((n=w.nextNode()))clean(n);
}
let pending=new Set(),queued=false;
function flush(){queued=false;const items=[...pending];pending.clear();for(const i of items)walk(i);}
new MutationObserver(ms=>{
  for(const m of ms){
    if(m.type==='characterData')pending.add(m.target);
    else for(const a of m.addedNodes)pending.add(a);
  }
  if(!queued){queued=true;requestAnimationFrame(flush);}
}).observe(document.documentElement,{childList:true,subtree:true,characterData:true});
if(document.body)walk(document.body);
})();";

	public void InjectUserCss(string css)
	{
		_customCss = css; // to reapply correctly on load
		css = FallbackFontCss + css;

		// escape rules
		// ` -> \` to prevent end of string
		// ${ -> \${ to prevent variable injection
		// Using a template string (``) instead of a quoted string ('') to not have to deal with javascript
		// newline weirdness (plus it behaves a bit like a verbatim string)
		css = css.Replace("`", @"\'");
		css = css.Replace("${", @"\${");

		// (()=>{...})() self executable function to prevent scope issues
		_browser.GetMainFrame().ExecuteJavaScriptAsync(StripEmojiScript);
		_browser.GetMainFrame().ExecuteJavaScriptAsync(
			"(()=>{const style = document.getElementById('user-css') ?? document.createElement('style');"
			+ "style.id = 'user-css'; style.textContent =`" + css + " `;document.head.append(style);})()");
	}

	public void Navigate(string newUrl)
	{
		// If navigating to the same _url, force a clean reload
		if (_browser?.Address == newUrl)
		{
			_browser.Reload(true);
			return;
		}

		// Otherwise load regularly
		_url = newUrl;
		_browser?.Load(newUrl);
	}

	/// <summary>Tabs that are not shown stop painting, so they cost almost nothing.</summary>
	public void SetVisible(bool visible)
	{
		if (_browser is null || !_browser.IsBrowserInitialized) { return; }

		var host = _browser.GetBrowserHost();
		host.WasHidden(!visible);
		if (visible) { host.Invalidate(PaintElementType.View); }
	}

	/// <summary>Pages such as Discord only count messages as read while the browser believes it has focus.</summary>
	public void SetFocus(bool focused)
	{
		if (_browser is null || !_browser.IsBrowserInitialized) { return; }

		_browser.GetBrowserHost().SetFocus(focused);
	}

	public void Find(string text, bool forward, bool findNext, bool stop)
	{
		if (_browser is null || !_browser.IsBrowserInitialized) { return; }

		if (stop || text.Length == 0)
		{
			_browser.GetBrowserHost().StopFinding(true);
			return;
		}

		_browser.GetBrowserHost().Find(text, forward, false, findNext);
	}

	public void NavCommand(NavCommand command)
	{
		if (_browser is null || !_browser.IsBrowserInitialized) { return; }

		switch (command)
		{
			case Common.Ipc.NavCommand.Back: _browser.Back(); break;
			case Common.Ipc.NavCommand.Forward: _browser.Forward(); break;
			case Common.Ipc.NavCommand.Reload: _browser.Reload(false); break;
			case Common.Ipc.NavCommand.HardReload: _browser.Reload(true); break;
			case Common.Ipc.NavCommand.Stop: _browser.Stop(); break;
		}
	}

	private void PublishNavState()
	{
		if (_browser is null) { return; }

		NavStateChanged?.Invoke(new NavStateMessage
		{
			Guid = Guid.Empty.ToByteArray(), // the caller fills in the real id
			Url = _browser.Address ?? "",
			Title = _title,
			CanGoBack = _browser.CanGoBack,
			CanGoForward = _browser.CanGoForward,
			IsLoading = _browser.IsLoading
		});
	}

	public void Zoom(float zoom)
	{
		_zoom = zoom;
		_browser?.SetZoomLevel(ScaleZoomLevel(zoom));
	}

	public void Mute(bool mute)
	{
		_muted = mute;
		_browser?.GetBrowserHost().SetAudioMuted(mute);
	}

	public void Debug()
	{
		_browser.ShowDevTools();
	}

	public void HandleMouseEvent(MouseButtonMessage msg)
	{
		// If the _browser isn't ready yet, noop
		if (_browser == null || !_browser.IsBrowserInitialized) { return; }

		var cursor = DpiScaling.ScaleViewPoint(msg.X, msg.Y);

		// Update the renderer's concept of the mouse cursor
		RenderHandler.SetMousePosition(cursor.X, cursor.Y);

		MouseEvent evt = new(cursor.X, cursor.Y, DecodeInputModifier(msg.Modifier));

		IBrowserHost? host = _browser.GetBrowserHost();

		// Ensure the mouse position is up to date
		host.SendMouseMoveEvent(evt, msg.Leaving);

		// Fire any relevant click events
		List<MouseButtonType> doubleClicks = DecodeMouseButtons(msg.Double);
		DecodeMouseButtons(msg.Down)
			.ForEach(button => host.SendMouseClickEvent(evt, button, false, doubleClicks.Contains(button) ? 2 : 1));
		DecodeMouseButtons(msg.Up).ForEach(button => host.SendMouseClickEvent(evt, button, true, 1));

		// CEF treats the wheel delta as mode 0, pixels. Bump up the numbers to match typical in-_browser experience.
		int deltaMult = 100;
		host.SendMouseWheelEvent(evt, (int)msg.WheelX * deltaMult, (int)msg.WheelY * deltaMult);
	}

	public void HandleKeyEvent(KeyEventMessage request)
	{
		_browser.GetBrowserHost().SendKeyEvent(request.Msg, request.WParam, request.LParam);
	}

	public void Resize(Size size)
	{
		// Need to resize renderer first, the _browser will check it (and hence the texture) when _browser.Size is set.
		RenderHandler.Resize(size);
		if (_browser is not null)
		{
			_browser.Size = size;
		}
	}

	private List<MouseButtonType> DecodeMouseButtons(MouseButton buttons)
	{
		List<MouseButtonType> result = new();
		if ((buttons & MouseButton.Primary) == MouseButton.Primary) { result.Add(MouseButtonType.Left); }

		if ((buttons & MouseButton.Secondary) == MouseButton.Secondary) { result.Add(MouseButtonType.Right); }

		if ((buttons & MouseButton.Tertiary) == MouseButton.Tertiary) { result.Add(MouseButtonType.Middle); }

		return result;
	}

	private CefEventFlags DecodeInputModifier(InputModifier modifier)
	{
		CefEventFlags result = CefEventFlags.None;
		if ((modifier & InputModifier.Shift) == InputModifier.Shift) { result |= CefEventFlags.ShiftDown; }

		if ((modifier & InputModifier.Control) == InputModifier.Control) { result |= CefEventFlags.ControlDown; }

		if ((modifier & InputModifier.Alt) == InputModifier.Alt) { result |= CefEventFlags.AltDown; }

		return result;
	}

	private double ScaleZoomLevel(float zoom)
	{
		if (Math.Abs(zoom - 100f) < 0.5f)
		{
			return 0;
		}

		return (5.46149645 * Math.Log(_zoom)) - 25.12;
	}
}