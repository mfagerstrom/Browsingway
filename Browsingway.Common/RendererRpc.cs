using Browsingway.Common.Ipc;
using System;
using System.Threading.Tasks;

namespace Browsingway.Common;

public class RendererRpc(string name) : IpcBase(name)
{
	public event Action<NewOverlayMessage>? NewOverlay;
	public event Action<NavigateMessage>? Navigate;
	public event Action<ResizeOverlayMessage>? ResizeOverlay;
	public event Action<InjectUserCssMessage>? InjectUserCss;
	public event Action<ZoomMessage>? Zoom;
	public event Action<MuteMessage>? Mute;
	public event Action<DebugMessage>? Debug;
	public event Action<RemoveOverlayMessage>? RemoveOverlay;
	public event Action<MouseButtonMessage>? MouseButton;
	public event Action<KeyEventMessage>? KeyEvent;
	public event Action<NavCommandMessage>? NavCommand;
	public event Action<VisibilityMessage>? Visibility;
	public event Action<FindMessage>? Find;
	public event Action<FocusMessage>? Focus;

	public async Task RendererReady(bool bHasDxSharedTexturesSupport)
	{
		await SendCall(new RpcCall() { RendererReady = new RendererReadyMessage() { HasDxSharedTexturesSupport = bHasDxSharedTexturesSupport } });
	}

	public async Task UpdateTexture(Guid id, IntPtr textureHandle)
	{
		await SendCall(new RpcCall() { UpdateTexture = new UpdateTextureMessage() { Guid = id.ToByteArray(), TextureHandle = (ulong)textureHandle } });
	}

	public async Task SetCursor(SetCursorMessage msg)
	{
		await SendCall(new RpcCall() { SetCursor = msg });
	}

	public async Task NavState(NavStateMessage msg)
	{
		await SendCall(new RpcCall() { NavState = msg });
	}

	public async Task OpenTab(Guid id, string url)
	{
		await SendCall(new RpcCall() { OpenTab = new OpenTabMessage() { Guid = id.ToByteArray(), Url = url } });
	}

	public async Task FindResult(Guid id, int count, int active)
	{
		await SendCall(new RpcCall() { FindResult = new FindResultMessage() { Guid = id.ToByteArray(), Count = count, Active = active } });
	}

	public async Task Download(Guid id, string fileName, string path, int state)
	{
		await SendCall(new RpcCall() { Download = new DownloadMessage() { Guid = id.ToByteArray(), FileName = fileName, Path = path, State = state } });
	}

	protected override void HandleCall(RpcCall call)
	{
		switch (call)
		{
			case { NewOverlay: not null }:
				NewOverlay?.Invoke(call.NewOverlay);
				break;
			case { Navigate: not null }:
				Navigate?.Invoke(call.Navigate);
				break;
			case { ResizeOverlay: not null }:
				ResizeOverlay?.Invoke(call.ResizeOverlay);
				break;
			case { InjectUserCss: not null }:
				InjectUserCss?.Invoke(call.InjectUserCss);
				break;
			case { Zoom: not null }:
				Zoom?.Invoke(call.Zoom);
				break;
			case { Mute: not null }:
				Mute?.Invoke(call.Mute);
				break;
			case { Debug: not null }:
				Debug?.Invoke(call.Debug);
				break;
			case { RemoveOverlay: not null }:
				RemoveOverlay?.Invoke(call.RemoveOverlay);
				break;
			case { MouseButton: not null }:
				MouseButton?.Invoke(call.MouseButton);
				break;
			case { KeyEvent: not null }:
				KeyEvent?.Invoke(call.KeyEvent);
				break;
			case { NavCommand: not null }:
				NavCommand?.Invoke(call.NavCommand);
				break;
			case { Visibility: not null }:
				Visibility?.Invoke(call.Visibility);
				break;
			case { Find: not null }:
				Find?.Invoke(call.Find);
				break;
			case { Focus: not null }:
				Focus?.Invoke(call.Focus);
				break;
		}
	}
}