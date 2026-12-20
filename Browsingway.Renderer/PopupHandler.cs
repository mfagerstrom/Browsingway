using CefSharp;
using CefSharp.Handler;

namespace Browsingway.Renderer;

/// <summary>Links that want a new window (target="_blank", window.open) load in the same page instead, since an overlay has nowhere to put a second window.</summary>
internal class PopupHandler : LifeSpanHandler
{
	protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, string targetUrl,
		string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture, IPopupFeatures popupFeatures,
		IWindowInfo windowInfo, IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
	{
		newBrowser = null;
		if (!string.IsNullOrEmpty(targetUrl)) { browser.MainFrame.LoadUrl(targetUrl); }

		return true; // cancel the popup
	}
}
