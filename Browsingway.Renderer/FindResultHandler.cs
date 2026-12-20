using CefSharp;
using CefSharp.Structs;

namespace Browsingway.Renderer;

/// <summary>Reports how many matches find-in-page found and which one is selected.</summary>
internal class FindResultHandler(Action<int, int> report) : IFindHandler
{
	public void OnFindResult(IWebBrowser chromiumWebBrowser, IBrowser browser, int identifier, int count, Rect selectionRect, int activeMatchOrdinal, bool finalUpdate)
	{
		report(count, activeMatchOrdinal);
	}
}
