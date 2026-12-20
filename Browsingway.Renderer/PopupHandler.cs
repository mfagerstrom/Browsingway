using CefSharp;
using CefSharp.Handler;

namespace Browsingway.Renderer;

/// <summary>Links that want a new window (target="_blank", window.open) open in a new tab of the overlay.</summary>
internal class PopupHandler(Action<string> openInNewTab) : LifeSpanHandler
{
	protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, string targetUrl,
		string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture, IPopupFeatures popupFeatures,
		IWindowInfo windowInfo, IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
	{
		newBrowser = null;
		if (!string.IsNullOrEmpty(targetUrl)) { openInNewTab(targetUrl); }

		return true; // cancel the popup
	}
}
