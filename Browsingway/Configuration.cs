using Browsingway.Common.Ipc;
using Dalamud.Configuration;

namespace Browsingway;

[Serializable]
internal class Configuration : IPluginConfiguration
{
	public List<InlayConfiguration> Inlays = new();
	public int Version { get; set; } = 0;
}

[Serializable]
internal class InlayConfiguration
{
	public bool ClickThrough;
	public int Framerate = 60;
	public Guid Guid;
	public bool Hidden;
	public bool Locked;
	public string Name = null!;
	public float Opacity = 100f;
	public bool TypeThrough;
	public string Url = null!;
	public float Zoom = 100f;
	public bool Disabled;
	public string CustomCss = "";
	public bool Muted;
	public bool ActOptimizations;
	public bool Fullscreen;
	public bool Toolbar = true;

	/// <summary>The addresses of the open tabs, so they come back after a restart. Empty means just the overlay's own address.</summary>
	public List<string> Tabs = new();

	public int ActiveTab;
	public bool HideOutOfCombat;
	public bool HideInPvP;
	public int HideDelay = 0;
}