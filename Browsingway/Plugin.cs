using Browsingway.Common;
using Dalamud.Interface;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;

namespace Browsingway;

public class Plugin : IDalamudPlugin
{
	private const string _command = "/bw";
	private const string _browserCommand = "/browser";

	private readonly DependencyManager _dependencyManager;
	private readonly Dictionary<Guid, Overlay> _overlays = new();
	private readonly string _pluginConfigDir;
	private readonly string _pluginDir;

	private RenderProcess? _renderProcess;
	private ActHandler _actHandler;
	private Settings? _settings;
	private Services _services;

	public Plugin(IDalamudPluginInterface pluginInterface)
	{
		// init services
		_services = pluginInterface.Create<Services>()!;

		_pluginDir = pluginInterface.AssemblyLocation.DirectoryName ?? "";
		if (String.IsNullOrEmpty(_pluginDir))
		{
			throw new Exception("Could not determine plugin directory");
		}

		_pluginConfigDir = pluginInterface.GetPluginConfigDirectory();

		_actHandler = new ActHandler();

		_dependencyManager = new DependencyManager(_pluginDir, _pluginConfigDir);
		_dependencyManager.DependenciesReady += (_, _) => DependenciesReady();
		_dependencyManager.Initialise();

		// Hook up render hook
		pluginInterface.UiBuilder.Draw += Render;
	}

	// Required for LivePluginLoader support
	public string AssemblyLocation { get; } = Assembly.GetExecutingAssembly().Location;
	public string Name => "Browsingway";

	public void Dispose()
	{
		foreach (Overlay overlay in _overlays.Values) { overlay.Dispose(); }

		_overlays.Clear();

		_renderProcess?.Dispose();

		_settings?.Dispose();

		Services.CommandManager.RemoveHandler(_command);
		Services.CommandManager.RemoveHandler(_browserCommand);

		WndProcHandler.Shutdown();
		DxHandler.Shutdown();

		_dependencyManager.Dispose();
	}

	private void DependenciesReady()
	{
		// Spin up DX handling from the plugin interface
		DxHandler.Initialise(Services.PluginInterface);

		// Spin up WndProc hook
		WndProcHandler.Initialise(DxHandler.WindowHandle);
		WndProcHandler.WndProcMessage += OnWndProc;

		// Boot the render process. This has to be done before initialising settings to prevent a
		// race condition overlays receiving a null reference.
		int pid = Process.GetCurrentProcess().Id;
		_renderProcess = new RenderProcess(pid, _pluginDir, _pluginConfigDir, _dependencyManager, Services.PluginLog);
		_renderProcess.Rpc!.RendererReady += msg =>
		{
			if (!msg.HasDxSharedTexturesSupport)
			{
				Services.PluginLog.Error("Could not initialize shared textures transport. Browsingway will not work.");
				return;
			}

			RunInOrder(() =>
			{
				if (_settings is not null)
				{
					_settings.HydrateOverlays();
				}
			});
		};
		_renderProcess.Rpc.SetCursor += msg =>
		{
			RunInOrder(() =>
			{
				Guid guid = new(msg.Guid.Span);
				_overlays.Values.FirstOrDefault(o => o.OwnsTab(guid))?.SetCursor(guid, msg.Cursor);
			});
		};
		_renderProcess.Rpc.NavState += msg =>
		{
			RunInOrder(() =>
			{
				Guid guid = new(msg.Guid.Span);
				_overlays.Values.FirstOrDefault(o => o.OwnsTab(guid))?.SetNavState(guid, msg.Url, msg.Title, msg.CanGoBack, msg.CanGoForward, msg.IsLoading);
			});
		};
		_renderProcess.Rpc.Download += msg =>
		{
			RunInOrder(() =>
			{
				string text = msg.State switch
				{
					0 => $"Downloading {msg.FileName}...",
					1 => $"Downloaded {msg.FileName} to {msg.Path}",
					_ => $"Download of {msg.FileName} failed."
				};
				Services.Chat.Print($"[Browsingway] {text}");
			});
		};
		_renderProcess.Rpc.FindResult += msg =>
		{
			RunInOrder(() =>
			{
				Guid guid = new(msg.Guid.Span);
				_overlays.Values.FirstOrDefault(o => o.OwnsTab(guid))?.SetFindResult(guid, msg.Count, msg.Active);
			});
		};
		_renderProcess.Rpc.OpenTab += msg =>
		{
			RunInOrder(() =>
			{
				Guid guid = new(msg.Guid.Span);
				_overlays.Values.FirstOrDefault(o => o.OwnsTab(guid))?.OpenTab(msg.Url);
			});
		};
		_renderProcess.Rpc.UpdateTexture += msg =>
		{
			RunInOrder(() =>
			{
				Guid guid = new(msg.Guid.Span);
				if (_overlays.Values.FirstOrDefault(o => o.OwnsTab(guid)) is { } overlay)
				{
					overlay.SetTexture(guid, (IntPtr)msg.TextureHandle);
				}
				else
				{
					Services.PluginLog.Error("Overlay Id not found");
				}
			});
		};
		_renderProcess.Start();

		// Prep settings
		_settings = new Settings();
		if (_settings is not null)
		{
			_settings.OverlayAdded += OnOverlayAdded;
			_settings.OverlayNavigated += OnOverlayNavigated;
			_settings.OverlayDebugged += OnOverlayDebugged;
			_settings.OverlayRemoved += OnOverlayRemoved;
			_settings.OverlayZoomed += OnOverlayZoomed;
			_settings.OverlayMuted += OnOverlayMuted;
			_actHandler.AvailabilityChanged += OnActAvailabilityChanged;
			_settings.OverlayUserCssChanged += OnUserCssChanged;
		}

		// Hook up the main BW command
		Services.CommandManager.AddHandler(_browserCommand,
			new CommandInfo(HandleBrowserCommand) {HelpMessage = "Open or close the browser window. Add an address or a search to open it, e.g. /browser ffxiv gil guide", ShowInHelp = true});
		Services.CommandManager.AddHandler(_command,
			new CommandInfo(HandleCommand) {HelpMessage = "Control Browsingway from the chat line! Type '/bw config' or open the settings for more info.", ShowInHelp = true});
	}

	private (bool, long) OnWndProc(WindowsMessage msg, ulong wParam, long lParam)
	{
		// Notify all the overlays of the wndproc, respond with the first capturing response (if any)
		// TODO: Yeah this ain't great but realistically only one will capture at any one time for now.
		IEnumerable<(bool, long)> responses = _overlays.Select(pair => pair.Value.WndProcMessage(msg, wParam, lParam));
		return responses.FirstOrDefault(pair => pair.Item1);
	}

	private void OnActAvailabilityChanged(object? sender, bool e)
	{
		_settings?.OnActAvailabilityChanged(e);
	}

	private void OnOverlayAdded(object? sender, InlayConfiguration overlayConfig)
	{
		if (_renderProcess is null || _settings is null)
		{
			return;
		}

		Overlay overlay = new(_renderProcess, overlayConfig, _pluginDir, _settings.RequestSave, _settings.Config);
		_overlays.TryAdd(overlayConfig.Guid, overlay);
	}

	private void HandleBrowserCommand(string command, string args)
	{
		if (_settings is null || _renderProcess is null) { return; }

		if (args.TrimStart().StartsWith("import", StringComparison.OrdinalIgnoreCase))
		{
			string message = ChromeImport.Run(args.Trim()[6..].Trim(), _settings.Config.Bookmarks);
			_settings.SaveNow();
			Services.Chat.Print($"[Browsingway] {message}");
			return;
		}

		(InlayConfiguration browser, bool existed) = _settings.EnsureBrowser();
		args = args.Trim();
		if (args.Length == 0)
		{
			// Without an address it is a switch: a new browser shows, an existing one hides or shows again.
			if (existed) { browser.Hidden = !browser.Hidden; }
			else { browser.Hidden = false; }
		}
		else
		{
			browser.Hidden = false;
			if (_overlays.TryGetValue(browser.Guid, out Overlay? overlay))
			{
				// A browser made just now starts on its first tab, so use that one.
				if (existed) { overlay.Open(args); }
				else { overlay.Navigate(Overlay.ToUrl(args)); }
			}
		}

		_settings.SaveNow();
	}

	private void OnOverlayNavigated(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Navigate(config.Url);
	}

	private void OnOverlayDebugged(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Debug();
	}

	private void OnOverlayRemoved(object? sender, InlayConfiguration config)
	{
		if (_overlays.Remove(config.Guid, out var overlay))
		{
			overlay.Dispose();
		}
	}

	private void OnOverlayZoomed(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Zoom(config.Zoom);
	}

	private void OnOverlayMuted(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Mute(config.Muted);
	}

	private void OnUserCssChanged(object? sender, InlayConfiguration config)
	{
		Overlay overlay = _overlays[config.Guid];
		overlay.InjectUserCss(config.CustomCss);
	}

	private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _fromRenderer = new();

	/// <summary>Runs this on the game's thread, after everything handed over before it. Dalamud runs what it is given for one frame in no fixed order,
	/// which could leave a page that had finished shown as loading.</summary>
	private void RunInOrder(Action action)
	{
		_fromRenderer.Enqueue(action);
		_ = Services.Framework.RunOnFrameworkThread(() =>
		{
			while (_fromRenderer.TryDequeue(out Action? next))
			{
				try { next(); }
				catch (Exception e) { Services.PluginLog.Error(e, "Could not handle a message from the browser"); }
			}
		});
	}

	/// <summary>From this shape on (3840 x 1200 is 3.2) cutscenes fill only the middle of the screen and leave room at the sides.</summary>
	private const float _ultraWide = 3f;

	private void Render()
	{
		// Dalamud hides a plugin's windows during cutscenes as a whole, so when the browser may stay, the rest is left out here.
		Vector2 screen = ImGui.GetMainViewport().Size;
		IUiBuilder ui = Services.PluginInterface.UiBuilder;
		ui.DisableCutsceneUiHide = screen.Y > 0 && screen.X / screen.Y >= _ultraWide;
		bool browserOnly = ui.CutsceneActive && ui.DisableCutsceneUiHide;

		if (!browserOnly)
		{
			_dependencyManager.Render();
			_settings?.Render();
		}

		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));

		_renderProcess?.EnsureRenderProcessIsAlive();
		_actHandler.Check();

		foreach ((Guid guid, Overlay overlay) in _overlays)
		{
			if (!browserOnly || guid == _settings?.Config.BrowserOverlay) { overlay.Render(); }
		}

		ImGui.PopStyleVar();
	}

	private void HandleCommand(string command, string rawArgs)
	{
		// Docs complain about perf of multiple splits.
		// I'm not convinced this is a sufficiently perf-critical path to care.
		string[] args = rawArgs.Split(null as char[], 2, StringSplitOptions.RemoveEmptyEntries);

		if (args.Length == 0)
		{
			Services.Chat.PrintError(
				"No subcommand specified. Valid subcommands are: config,overlay.");
			return;
		}

		string subcommandArgs = args.Length > 1 ? args[1] : "";

		switch (args[0])
		{
			case "config":
				_settings?.HandleConfigCommand(subcommandArgs);
				break;
			case "inlay":
				_settings?.HandleOverlayCommand(subcommandArgs);
				break;
			case "overlay":
				_settings?.HandleOverlayCommand(subcommandArgs);
				break;
			default:
				Services.Chat.PrintError(
					$"Unknown subcommand '{args[0]}'. Valid subcommands are: config,overlay,inlay.");
				break;
		}
	}
}