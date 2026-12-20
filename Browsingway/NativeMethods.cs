using System.Runtime.InteropServices;

namespace Browsingway;

// Enums are not comprehensive for the sake of omitting stuff I won't use.
internal enum WindowLongType
{
	GWL_WNDPROC = -4
}

internal enum WindowsMessage
{
	WM_KEYDOWN = 0x0100,
	WM_KEYUP = 0x0101,
	WM_CHAR = 0x0102,
	WM_SYSKEYDOWN = 0x0104,
	WM_SYSKEYUP = 0x0105,
	WM_SYSCHAR = 0x0106,

	WM_LBUTTONDOWN = 0x0201
}

internal enum VirtualKey
{
	Shift = 0x10,
	Control = 0x11,
	Tab = 0x09,
	F = 0x46,
	Zero = 0x30,
	Add = 0x6B,
	Subtract = 0x6D,
	OemPlus = 0xBB,
	OemMinus = 0xBD,
	T = 0x54,
	W = 0x57,
	Alt = 0x12,
	Left = 0x25,
	Right = 0x27,
	L = 0x4C,
	F5 = 0x74
}

internal class NativeMethods
{
	public static bool IsKeyDown(VirtualKey key)
	{
		return (GetKeyState((int)key) & 0x8000) != 0;
	}

	public static bool IsKeyActive(VirtualKey key)
	{
		return (GetKeyState((int)key) & 1) == 1;
	}

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, WindowLongType nIndex);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, WindowLongType nIndex, IntPtr dwNewLong);

	[DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
	public static extern long CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, ulong wParam, long lParam);

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int nVirtKey);
}