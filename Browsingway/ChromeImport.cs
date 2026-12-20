using System.Text.Json;

namespace Browsingway;

/// <summary>Copies bookmarks out of a Chrome profile on the Linux side. Passwords and cookies are locked with a key the game cannot reach, so only bookmarks come across.</summary>
internal static class ChromeImport
{
	private static readonly string[] RootNames = ["bookmark_bar", "other", "synced"];
	private static readonly Dictionary<string, string> RootTitles = new()
	{
		["bookmark_bar"] = "Bookmarks bar",
		["other"] = "Other bookmarks",
		["synced"] = "Mobile bookmarks"
	};

	private record Profile(string Directory, string Folder, string Email, string Name);

	/// <summary>Imports the profile named by its folder, email address or name. Without a name it only lists what it found.</summary>
	public static string Run(string which, List<Bookmark> into)
	{
		string? root = ConfigFolder();
		if (root is null) { return "Could not find a Chrome profile folder. Is Chrome installed on this computer?"; }

		List<Profile> profiles = ReadProfiles(root);
		if (profiles.Count == 0) { return "No Chrome profiles found."; }

		if (which.Length == 0)
		{
			return "Chrome profiles: " + string.Join("; ", profiles.Select(p => $"{p.Email} ({p.Name})")) + ". Type /browser import followed by the address or name to bring in its bookmarks.";
		}

		Profile? profile = profiles.FirstOrDefault(p => string.Equals(p.Email, which, StringComparison.OrdinalIgnoreCase)
		                                               || string.Equals(p.Name, which, StringComparison.OrdinalIgnoreCase)
		                                               || string.Equals(p.Folder, which, StringComparison.OrdinalIgnoreCase));
		if (profile is null) { return $"No Chrome profile called {which}. Type /browser import on its own to see the choices."; }

		int added = 0;
		foreach (string file in new[] { "Bookmarks", "AccountBookmarks" })
		{
			string path = Path.Combine(profile.Directory, file);
			if (!File.Exists(path)) { continue; }

			try
			{
				added += Read(path, into);
			}
			catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
			{
				return $"Could not read {file}: {e.Message}";
			}
		}

		return added == 0 ? "Nothing new to import." : $"Imported {added} bookmarks from {profile.Email}. Open the bookmarks button in the browser toolbar to see them.";
	}

	private static string? ConfigFolder()
	{
		var homes = new List<string>();
		string? home = Environment.GetEnvironmentVariable("HOME");

		// Under Wine the Linux file system is the Z: drive.
		if (!string.IsNullOrEmpty(home) && home.StartsWith('/')) { homes.Add("Z:" + home.Replace('/', '\\')); }

		try
		{
			if (Directory.Exists(@"Z:\home")) { homes.AddRange(Directory.GetDirectories(@"Z:\home")); }
		}
		catch (IOException) { }

		homes.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
		foreach (string h in homes)
		{
			foreach (string sub in new[] { @".config\google-chrome", @".config\chromium", @"Google\Chrome\User Data" })
			{
				string path = Path.Combine(h, sub);
				if (File.Exists(Path.Combine(path, "Local State"))) { return path; }
			}
		}

		return null;
	}

	private static List<Profile> ReadProfiles(string root)
	{
		var result = new List<Profile>();
		using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Local State")));
		if (!doc.RootElement.TryGetProperty("profile", out var profile) || !profile.TryGetProperty("info_cache", out var cache)) { return result; }

		foreach (var entry in cache.EnumerateObject())
		{
			string email = entry.Value.TryGetProperty("user_name", out var u) ? u.GetString() ?? "" : "";
			string name = entry.Value.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
			result.Add(new Profile(Path.Combine(root, entry.Name), entry.Name, email.Length > 0 ? email : entry.Name, name));
		}

		return result;
	}

	private static int Read(string path, List<Bookmark> into)
	{
		using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
		if (!doc.RootElement.TryGetProperty("roots", out var roots)) { return 0; }

		int added = 0;
		foreach (string name in RootNames)
		{
			if (roots.TryGetProperty(name, out var node)) { added += Walk(node, RootTitles[name], into); }
		}

		return added;
	}

	private static int Walk(JsonElement folder, string path, List<Bookmark> into)
	{
		int added = 0;
		if (!folder.TryGetProperty("children", out var children)) { return 0; }

		foreach (var child in children.EnumerateArray())
		{
			string type = child.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
			string title = child.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
			if (type == "folder")
			{
				added += Walk(child, path + "/" + title.Replace('/', '-'), into);
			}
			else if (type == "url" && child.TryGetProperty("url", out var u) && u.GetString() is { } url
			         && (url.StartsWith("http://") || url.StartsWith("https://"))
			         && !into.Any(b => b.Url == url && b.Folder == path))
			{
				into.Add(new Bookmark { Title = title.Length > 0 ? title : url, Url = url, Folder = path });
				added++;
			}
		}

		return added;
	}
}
