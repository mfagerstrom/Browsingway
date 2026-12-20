using CefSharp;

namespace Browsingway.Renderer;

/// <summary>Saves downloads to the Downloads folder without asking, and reports when they start and finish.</summary>
internal class DownloadHandler(Action<string, string, int> report) : IDownloadHandler
{
	public bool CanDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, string url, string requestMethod) => true;

	public bool OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IBeforeDownloadCallback callback)
	{
		using (callback)
		{
			string path = UniquePath(Path.Combine(DownloadFolder(), SafeName(downloadItem.SuggestedFileName)));
			callback.Continue(path, false);
			report(Path.GetFileName(path), path, 0);
		}

		return true;
	}

	public void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IDownloadItemCallback callback)
	{
		if (downloadItem.IsComplete) { report(Path.GetFileName(downloadItem.FullPath), downloadItem.FullPath, 1); }
		else if (downloadItem.IsCancelled) { report(Path.GetFileName(downloadItem.FullPath), downloadItem.FullPath, 2); }
	}

	/// <summary>The real Downloads folder. Under Wine the game cannot see the Linux home as its own, but it is reachable through the Z: drive.</summary>
	private static string DownloadFolder()
	{
		string? home = Environment.GetEnvironmentVariable("HOME");
		string folder = !string.IsNullOrEmpty(home) && home.StartsWith('/')
			? "Z:" + Path.Combine(home, "Downloads").Replace('/', '\\')
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
		try
		{
			Directory.CreateDirectory(folder);
		}
		catch (Exception)
		{
			folder = Path.GetTempPath();
		}

		return folder;
	}

	private static string SafeName(string name)
	{
		name = string.Concat((string.IsNullOrWhiteSpace(name) ? "download" : name).Split(Path.GetInvalidFileNameChars()));
		return name.Length == 0 ? "download" : name;
	}

	private static string UniquePath(string path)
	{
		string folder = Path.GetDirectoryName(path)!;
		string name = Path.GetFileNameWithoutExtension(path);
		string extension = Path.GetExtension(path);
		for (int n = 1; File.Exists(path); n++) { path = Path.Combine(folder, $"{name} ({n}){extension}"); }

		return path;
	}
}
