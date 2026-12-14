// AppHopper - macOS-AltTab-style application switcher for Windows.
// Alt+Tab is fully taken over: one entry per window of every other app (the
// current app keeps only its foreground window), live DWM thumbnails, click
// an entry to switch, click outside / press Esc to cancel, hold Alt and tap
// Tab to cycle, Shift+Tab reverses.
// Alt+` (PowerToys Window Hopper) and Win+Tab stay untouched.
//
// The switcher UI is a faithful port of PowerToys Window Hopper's overlay
// (src/modules/AltWindowCycle, MIT): two stacked windows - an opaque rounded
// panel that hosts the live DWM thumbnails, and an UpdateLayeredWindow chrome
// on top that draws the WinUI-style cards, headers, accent focus ring and page
// indicator. Theme (light/dark) and the accent color follow the OS. Only the
// floating UI is ever touched; no other window's styles, visibility, taskbar
// or virtual-desktop assignment are modified.

using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// Version resource: csc turns these into the PE's VS_VERSIONINFO (Explorer
// "Properties -> Details") without any build.bat change. Bump once per
// release - the tray tooltip and the startup log line read it back at
// runtime via AppVersion. Keep app.manifest's assemblyIdentity version in
// sync: it is a separate Win32 SxS label, not part of VS_VERSIONINFO.
[assembly: System.Reflection.AssemblyVersion("1.5.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.5.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.5.0")]

namespace AppHopper
{
    // ================= Win32 interop =================
    // Every P/Invoke declaration, Win32 constant, struct and COM import,
    // gathered into one place (the NativeMethods role in a multi-file
    // project) so the rest of the file is plain C#. Same single file,
    // so the csc one-liner in build.bat keeps working unchanged.
    static class NativeMethods
    {
        // ================= Win32 =================
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        public const int WH_KEYBOARD_LL = 13;
        public const int WH_MOUSE_LL = 14;
        public const uint LLKHF_UP = 0x80;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_LBUTTONUP = 0x0202;
        public const int WM_MOUSEWHEEL = 0x020A;
        public const int VK_TAB = 0x09;
        public const int VK_MENU = 0x12;
        public const int VK_LMENU = 0xA4;
        public const int VK_RMENU = 0xA5;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint LLKHF_ALTDOWN = 0x20;
        public const uint INPUT_KEYBOARD = 1;
        public const int VK_LWIN = 0x5B;
        public const int VK_RWIN = 0x5C;
        public const int VK_CONTROL = 0x11;
        public const int VK_LCONTROL = 0xA2;
        public const int VK_RCONTROL = 0xA3;
        public const int VK_LSHIFT = 0xA0;
        public const int VK_RSHIFT = 0xA1;
        public const int VK_F24 = 0x87;
        public const int VK_SHIFT = 0x10;
        public const int VK_ESCAPE = 0x1B;
        public const int VK_LEFT = 0x25;
        public const int VK_UP = 0x26;
        public const int VK_RIGHT = 0x27;
        public const int VK_DOWN = 0x28;
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_APPWINDOW = 0x00040000;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_LAYERED = 0x00080000;
        public const uint GW_OWNER = 4;
        public const int GCLP_HICONSM = -34;
        public const int GCLP_HICON = -14;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const int MDT_EFFECTIVE_DPI = 0;
        public const int SW_RESTORE = 9;
        public const uint SHGFI_ICON = 0x100;
        public const uint SHGFI_LARGEICON = 0x0;
        public const uint SHGFI_USEFILEATTRIBUTES = 0x10;
        public const int ULW_ALPHA = 2;
        public const int LWA_COLORKEY = 0x1, LWA_ALPHA = 0x2;
        public const byte AC_SRC_OVER = 0, AC_SRC_ALPHA = 1;
        public const int ICON_SMALL2 = 2, ICON_BIG = 1;
        public const uint WM_GETICON = 0x7F;
        public const uint SMTO_ABORTIFHUNG = 0x2;
        public const uint SMTO_ERRORONEXIT = 0x20;

        public const int WM_APP_START = 0x8000 + 1;
        public const int WM_APP_NEXT = 0x8000 + 2;
        public const int WM_APP_PREV = 0x8000 + 3;
        public const int WM_APP_COMMIT = 0x8000 + 4;
        public const int WM_APP_CANCEL = 0x8000 + 5;
        public const int WM_APP_COMMITAT = 0x8000 + 6;
        public const int WM_APP_EXIT = 0x8000 + 7;
        public const int WM_APP_UNREGISTER_THUMBS = 0x8000 + 8;
        public const int WM_APP_MOVE_ROW = 0x8000 + 9;
        public const int WM_APP_LAST = WM_APP_MOVE_ROW;

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        // The mouse member fixes INPUT's union size/alignment on both x86/x64.
        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public UIntPtr dwExtraInfo;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public UIntPtr dwExtraInfo;
        }
        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mouse;
            [FieldOffset(0)] public KEYBDINPUT keyboard;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public INPUTUNION data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DWM_THUMBNAIL_PROPERTIES
        {
            public uint dwFlags;
            public RECT rcDestination;
            public RECT rcSource;
            public byte opacity;
            public bool fVisible;
            public bool fSourceClientAreaOnly;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFOW
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")]
        public static extern bool CloseDesktop(IntPtr desktop);
        [StructLayout(LayoutKind.Sequential)]
        public struct LASTINPUTINFO { public uint cbSize, dwTime; }
        [DllImport("user32.dll")]
        public static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public long CreationTime, LastAccessTime, LastWriteTime;
            public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks;
            public uint FileIndexHigh, FileIndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileInformationByHandle(IntPtr hFile, ref BY_HANDLE_FILE_INFORMATION info);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);
        [DllImport("wtsapi32.dll")]
        public static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool EnableWindow(IntPtr hWnd, bool enable);
        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        public delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime);
        public const uint EVENT_SYSTEM_FOREGROUND = 3;
        public const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x0020;
        public const uint EVENT_OBJECT_CREATE = 0x8000;
        public const uint EVENT_OBJECT_DESTROY = 0x8001;
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint EVENT_OBJECT_HIDE = 0x8003;
        public const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
        public const uint EVENT_OBJECT_CLOAKED = 0x8017;
        public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
        public const int OBJID_WINDOW = 0;
        public const int CHILDID_SELF = 0;
        public const uint GA_ROOT = 2;
        public const uint WINEVENT_OUTOFCONTEXT = 0;
        public const uint WINEVENT_SKIPOWNPROCESS = 2;
        [DllImport("user32.dll")]
        public static extern bool IsHungAppWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("user32.dll")]
        public static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")]
        public static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint milliseconds, uint wakeMask, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr hWnd);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool MoveFileEx(string existing, string replacement, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string path, uint access, uint sharing,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);
        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint nCmd);
        [DllImport("user32.dll")]
        public static extern IntPtr GetLastActivePopup(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        // GetClassLongW truncates an HICON to 32 bits on x64; always use the
        // pointer-sized variant for icon handles.
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        public static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        public static extern IntPtr CopyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessage(string text);
        [DllImport("user32.dll")]
        public static extern bool RegisterShellHookWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool DeregisterShellHookWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int maxCount);
        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        // Needed to spot a fully transparent (opacity 0) layered window: such a
        // window is visible and uncloaked, but there is nothing to show and no
        // entry worth offering in the switcher.
        [DllImport("user32.dll")]
        public static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out int crKey, out byte bAlpha, out int dwFlags);
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")]
        public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
        [StructLayout(LayoutKind.Sequential)]
        public struct UPDATELAYEREDWINDOWINFO
        {
            public int cbSize;
            public IntPtr hdcDst;
            public IntPtr pptDst;
            public IntPtr psize;
            public IntPtr hdcSrc;
            public IntPtr pptSrc;
            public int crKey;
            public IntPtr pblend;
            public int dwFlags;
            public IntPtr prcDirty;
        }
        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UPDATELAYEREDWINDOWINFO pULWInfo);
        [DllImport("user32.dll")]
        public static extern IntPtr BeginDeferWindowPos(int nNumWindows);
        [DllImport("user32.dll")]
        public static extern IntPtr DeferWindowPos(IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        public static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);
        [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")]
        public static extern void ZeroMemory(IntPtr destination, UIntPtr length);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        public static extern void CopyMemory(IntPtr destination, IntPtr source, UIntPtr length);
        [DllImport("dwmapi.dll")]
        public static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr phThumbnailId);
        [DllImport("dwmapi.dll")]
        public static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnailId, ref DWM_THUMBNAIL_PROPERTIES ptnc);
        [DllImport("dwmapi.dll")]
        public static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);
        [DllImport("dwmapi.dll")]
        public static extern int DwmQueryThumbnailSourceSize(IntPtr hThumbnail, out SIZE psize);
        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder appId);

        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        public class ApplicationActivationManagerClass { }

        [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
                [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint pid);
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx, cy; }

        // ================= IVirtualDesktopManager (read-only use) =================
        [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b0f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IVirtualDesktopManager
        {
            [PreserveSig]
            int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out bool onCurrentDesktop);
        }

        [ComImport, Guid("9acda8ce-73d8-41a4-9373-4030c759a53e")]
        public class VirtualDesktopManagerClass { }
    }

    // ================= Pure overlay/cycle logic =================
    // Pure functions mirroring PowerToys AltWindowCycle's
    // AltWindowCycleLogic.h: no Win32 calls, so the layout/cycle math
    // stays unit-testable and the port's fidelity to the reference is
    // checkable by inspection.
    static class Logic
    {
        public const int MaxColumns = 6;
        // topmost apps are offset past every non-topmost one (their raw
        // Z-order position is meaningless: always painted above
        // everything else regardless of activation)
        public const int TopmostSortOffset = 0x40000000;

        public struct OverlayLayout
        {
            public double scale;
            public int pad, gap, tileW, tileH, headerH, previewH, inner, radius, iconSize;
            public int cols, rows, pageSize;
            public int panelX, panelY, panelW, panelH;
            // Row geometry. rowCount[r] = how many tiles row r holds, rowX[r]
            // that row's left edge. Rows are filled one at a time - the last
            // one is the only short one - but every row is centred, so a
            // short last row leaves its slack split on both sides instead of
            // one ragged right edge.
            public int[] rowCount;
            public int[] rowX;
        }

        public static int Scaled(double scale, int v) { return (int)(v * scale + 0.5); }

        static bool SingleTileFits(double scale, int workW, int workH)
        {
            int pad = Scaled(scale, 32);
            int width = 2 * pad + Scaled(scale, 270);
            int height = 2 * pad + Scaled(scale, 48) + 2 * Scaled(scale, 6) + Scaled(scale, 142);
            return width <= workW && height <= workH;
        }

        public static NativeMethods.RECT TileRect(ref OverlayLayout L, int index)
        {
            int row, col;
            if (L.rowCount != null && L.rows > 0)
            {
                row = L.rows - 1;
                col = index;
                for (int r = 0; r < L.rows; r++)
                {
                    if (col < L.rowCount[r]) { row = r; break; }
                    col -= L.rowCount[r];
                }
            }
            else
            {
                int c = L.cols > 0 ? L.cols : 1;
                row = index / c;
                col = index % c;
            }
            int left = (L.rowX != null && row < L.rowX.Length ? L.rowX[row] : L.pad) + col * (L.tileW + L.gap);
            int top = L.pad + row * (L.tileH + L.gap);
            return new NativeMethods.RECT { Left = left, Top = top, Right = left + L.tileW, Bottom = top + L.tileH };
        }

        public static NativeMethods.RECT PreviewRect(ref OverlayLayout L, NativeMethods.RECT tile)
        {
            int stroke = Scaled(L.scale, 1);
            return new NativeMethods.RECT { Left = tile.Left + stroke, Top = tile.Top + L.headerH, Right = tile.Right - stroke, Bottom = tile.Bottom - stroke };
        }

        public static NativeMethods.RECT HeaderRect(ref OverlayLayout L, NativeMethods.RECT tile)
        {
            int margin = Scaled(L.scale, 12);
            return new NativeMethods.RECT { Left = tile.Left + margin, Top = tile.Top, Right = tile.Right - margin, Bottom = tile.Top + L.headerH };
        }

        public static NativeMethods.RECT CoverSource(NativeMethods.RECT dest, NativeMethods.RECT avail)
        {
            int aw = avail.Right - avail.Left, ah = avail.Bottom - avail.Top;
            int dw = dest.Right - dest.Left, dh = dest.Bottom - dest.Top;
            if (aw <= 0 || ah <= 0 || dw <= 0 || dh <= 0) return avail;
            double destA = (double)dw / dh, srcA = (double)aw / ah;
            if (srcA > destA)
            {
                int cw = (int)(ah * destA + 0.5); if (cw < 1) cw = 1;
                int x = avail.Left + (aw - cw) / 2;
                return new NativeMethods.RECT { Left = x, Top = avail.Top, Right = x + cw, Bottom = avail.Bottom };
            }
            int ch = (int)(aw / destA + 0.5); if (ch < 1) ch = 1;
            int y = avail.Top + (ah - ch) / 2;
            return new NativeMethods.RECT { Left = avail.Left, Top = y, Right = avail.Right, Bottom = y + ch };
        }

        public static void ComputeLayout(NativeMethods.RECT work, int windowCount, double scale, ref OverlayLayout L)
        {
            int workW = work.Right - work.Left, workH = work.Bottom - work.Top;
            // The normal DPI layout is unchanged whenever one tile fits. On a
            // smaller work area, find the largest scale that fits a complete
            // tile, evaluating the same integer rounding used by the layout.
            if (workW > 0 && workH > 0 && scale > 0 && !SingleTileFits(scale, workW, workH))
            {
                double low = 0, high = scale;
                for (int i = 0; i < 48; i++)
                {
                    double candidate = (low + high) / 2;
                    if (SingleTileFits(candidate, workW, workH)) low = candidate;
                    else high = candidate;
                }
                scale = low;
            }
            L.scale = scale;
            L.pad = Scaled(scale, 32);
            L.gap = Scaled(scale, 26);
            L.tileW = Scaled(scale, 270);
            L.headerH = Scaled(scale, 48);
            L.previewH = Scaled(scale, 142);
            L.inner = Scaled(scale, 6);
            L.radius = Scaled(scale, 10);
            L.iconSize = Scaled(scale, 16);
            L.tileH = L.headerH + L.inner + L.previewH + L.inner;

            int count = windowCount < 0 ? 0 : windowCount;
            int colsFromWork = (workW - 2 * L.pad + L.gap) / (L.tileW + L.gap);
            if (colsFromWork < 1) colsFromWork = 1;
            int colsMax = Math.Min(MaxColumns, colsFromWork);
            if (colsMax < 1) colsMax = 1;

            int rowsFromWork = (workH - 2 * L.pad + L.gap) / (L.tileH + L.gap);
            if (rowsFromWork < 1) rowsFromWork = 1;

            // Fill one row completely before starting the next, then centre
            // each row within the panel: only the last row is ever short, so
            // it is the only one that moves, and its leftover slack is split
            // evenly to both sides instead of pooling on the right.
            int totalRows = (count + colsMax - 1) / colsMax;
            if (totalRows < 1) totalRows = 1;
            L.rows = Math.Min(totalRows, rowsFromWork);
            if (L.rows < 1) L.rows = 1;
            L.pageSize = Math.Min(count, L.rows * colsMax);
            if (L.pageSize < 0) L.pageSize = 0;
            // The panel is only as wide as the WIDEST ROW THAT IS ACTUALLY
            // USED - never the column limit. Two windows must give a
            // two-tile-wide bar, not a six-tile-wide one with four tiles'
            // worth of empty background on both sides.
            L.cols = Math.Min(colsMax, L.pageSize);

            L.rowCount = new int[L.rows];
            L.rowX = new int[L.rows];
            for (int r = 0; r < L.rows; r++)
            {
                int left = L.pageSize - r * colsMax;
                L.rowCount[r] = left >= colsMax ? colsMax : (left > 0 ? left : 0);
                L.rowX[r] = L.pad + (L.cols - L.rowCount[r]) * (L.tileW + L.gap) / 2;
            }

            L.panelW = 2 * L.pad + L.cols * L.tileW + Math.Max(0, L.cols - 1) * L.gap;
            L.panelH = 2 * L.pad + L.rows * L.tileH + Math.Max(0, L.rows - 1) * L.gap;
            L.panelX = work.Left + (workW - L.panelW) / 2;
            L.panelY = work.Top + (workH - L.panelH) / 2;
            if (L.panelX < work.Left) L.panelX = work.Left;
            if (L.panelY < work.Top) L.panelY = work.Top;
        }

        public static int PageStartFor(int selected, int windowCount, int pageSize)
        {
            if (windowCount <= 0 || pageSize <= 0) return 0;
            int idx = Math.Max(0, Math.Min(selected, windowCount - 1));
            return (idx / pageSize) * pageSize;
        }

        // Slot the session opens on. A one-app cycle has nowhere to go, so its
        // only entry is preselected: releasing Alt then stays on the window the
        // user is already in instead of advancing past the end of the list.
        // With two or more apps the pinned current app owns slot 0 and the
        // cycle starts on 1, which is the "next app" the user asked for.
        public static int InitialIndex(int count, bool reverse, bool fgPinned)
        {
            if (count <= 1) return 0;
            return reverse ? count - 1 : (fgPinned ? 1 : 0);
        }

        // Only a plain Alt+Tab (with optional Shift) is ours to capture.
        // Ctrl+Alt+Tab is a native shell variant that keeps its switcher
        // open after the modifiers are released, and Win+Tab belongs to
        // Task View; taking either breaks the platform input contract.
        public static bool ShouldCaptureTab(bool altDown, bool ctrlDown, bool winDown)
        {
            return altDown && !ctrlDown && !winDown;
        }


        // The pinned entry (the current one) sorts first, then the switcher's
        // own activation history (most recent first), then non-topmost apps by
        // Z-order rank, with topmost apps offset past every non-topmost one.
        // Which entry is pinned is decided once by the caller, so exactly one
        // entry can ever sit in slot 0.
        public static int AppSortKey(AppEntry e, IntPtr pin)
        {
            if (e.ReprHwnd == pin) return int.MinValue;
            if (e.Mru >= 0) return int.MinValue + 1 + e.Mru;
            return (e.Topmost ? TopmostSortOffset : 0) + e.Rank;
        }
    }

    // ================= cycled-window model =================
    // One entry per eligible top-level window: representative window plus the
    // grouping/paint state the overlay needs.
    class AppEntry
    {
        public IntPtr ReprHwnd;
        public string Exe;
        public string Title;
        public Icon Icon;      // shared handle (window icons) or owned clone
        public IntPtr Thumb = IntPtr.Zero;
        public int Rank;       // Z-order rank of the representative window
        // Position in the switcher's own activation history, -1 when the
        // window has not been activated through the overlay. Sorting by this
        // first is what makes "Alt+Tab once" return to the window the user
        // actually came from; Z-order is only a proxy for that and is wrong
        // whenever the shell moves windows without a user activation.
        public int Mru = -1;
        public bool Topmost;   // representative window is WS_EX_TOPMOST
        // Stable identity across re-enumerations: "exe|hwnd" distinguishes
        // multiple windows of the same application. The in-session refresh
        // matches entries on this, so a surviving window keeps its slot.
        public string Key;
        // An owned WS_EX_APPWINDOW window can represent its owner chain when
        // the root is not presentable. It follows the same per-window identity
        // and current-application filtering as every other entry.
        public bool OwnEntry;
    }

    static class Program
    {

        static NativeMethods.IVirtualDesktopManager _vdm;

        static bool OnCurrentDesktop(IntPtr hwnd, bool fallback = true)
        {
            try
            {
                bool on;
                if (_vdm == null || _vdm.IsWindowOnCurrentVirtualDesktop(hwnd, out on) != 0) return fallback;
                return on;
            }
            catch { return fallback; }
        }

        // ================= theme / accent =================
        // Both values come from the registry and only change when the user
        // changes a personalization setting, so they are read once and
        // invalidated by WM_SETTINGCHANGE / WM_DWMCOLORIZATIONCOLORCHANGED.
        // Every Alt+Tab previously paid two registry open/read/close round
        // trips on the first-paint path.
        static bool _themeCached;
        static bool _cachedLight;
        static Color _cachedAccent;

        static void InvalidateThemeCache() { _themeCached = false; }

        static void EnsureThemeCache()
        {
            if (_themeCached) return;
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    _cachedLight = v is int && (int)v != 0;
                }
            }
            catch { _cachedLight = false; }
            _cachedAccent = Color.FromArgb(255, 0, 120, 215);
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    var v = k == null ? null : k.GetValue("AccentColor");
                    if (v is int)
                    {
                        int c = (int)v & 0x00FFFFFF;
                        _cachedAccent = Color.FromArgb(255, c & 0xFF, (c >> 8) & 0xFF, (c >> 16) & 0xFF);
                    }
                }
            }
            catch { }
            _themeCached = true;
        }

        static bool LightTheme()
        {
            EnsureThemeCache();
            return _cachedLight;
        }

        static Color AccentColor()
        {
            EnsureThemeCache();
            return _cachedAccent;
        }

        static Color CardColor(bool light) { return light ? Color.FromArgb(179, 255, 255, 255) : Color.FromArgb(210, 18, 18, 18); }
        static Color CardSolid(bool light) { return light ? Color.FromArgb(255, 248, 248, 248) : Color.FromArgb(255, 20, 20, 20); }
        static Color CardStrokeC(bool light) { return light ? Color.FromArgb(15, 0, 0, 0) : Color.FromArgb(25, 0, 0, 0); }
        static Color PanelStrokeC(bool light) { return light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(64, 255, 255, 255); }
        static Color PanelFillC(bool light) { return light ? Color.FromArgb(255, 243, 243, 243) : Color.FromArgb(255, 84, 84, 84); }
        static Color HeaderTextC(bool light) { return light ? Color.FromArgb(255, 26, 26, 26) : Color.FromArgb(255, 235, 235, 235); }
        static Color FocusShadowC(bool light) { return light ? Color.FromArgb(120, 255, 255, 255) : Color.FromArgb(150, 0, 0, 0); }

        // ================= tray icon =================
        // Drawn at runtime so the build stays single-file and zero-dependency
        // (no .ico asset shipped). Colors are a fixed brand palette, not the
        // OS accent: two borderless overlapping Fluent blue window tiles
        // (cyan-blue back tile upper-right, deep-blue front tile lower-left
        // with a soft shadow separation and white header pill), readable on
        // light and dark taskbars alike.
        static Icon _trayIcon;   // NotifyIcon does not own its Icon; keep this alive or the HICON gets finalized away

        static void FillTrayRoundRect(Graphics g, Brush brush, float x, float y, float w, float h, float r)
        {
            using (var path = new GraphicsPath())
            {
                if (r <= 0.1f)
                {
                    path.AddRectangle(new RectangleF(x, y, w, h));
                }
                else
                {
                    float d = Math.Min(Math.Min(w, h), 2 * r);
                    path.AddArc(x, y, d, d, 180, 90);
                    path.AddArc(x + w - d, y, d, d, 270, 90);
                    path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
                    path.AddArc(x, y + h - d, d, d, 90, 90);
                    path.CloseFigure();
                }
                g.FillPath(brush, path);
            }
        }

        static Icon MakeTrayIcon()
        {
            int size = 16;
            try
            {
                using (var g = Graphics.FromHwnd(IntPtr.Zero))
                    size = Math.Max(16, (int)Math.Round(g.DpiX * 16 / 96.0));
            }
            catch { }
            if ((size & 1) == 1) size++;   // even sizes rasterize cleaner

            float cr = Math.Max(1.6f, size * 0.13f);
            float bx = size * 0.28f, by = size * 0.06f, bw = size * 0.66f, bh = size * 0.54f;
            float fx = size * 0.06f, fy = size * 0.38f, fw = size * 0.66f, fh = size * 0.56f;

            using (var bmp = new Bitmap(size, size))
            using (var g2 = Graphics.FromImage(bmp))
            {
                g2.SmoothingMode = SmoothingMode.AntiAlias;
                g2.PixelOffsetMode = PixelOffsetMode.HighQuality;

                // back window tile, upper-right
                using (var br = new LinearGradientBrush(
                    new RectangleF(bx, by, bw, bh),
                    Color.FromArgb(255, 0x40, 0xC4, 0xFF),
                    Color.FromArgb(255, 0x00, 0x91, 0xEA),
                    45f))
                {
                    br.WrapMode = WrapMode.TileFlipXY;
                    FillTrayRoundRect(g2, br, bx, by, bw, bh, cr);
                }

                // soft drop-shadow separating front tile from back tile and light taskbars
                using (var shadow = new SolidBrush(Color.FromArgb(75, 0, 0, 0)))
                    FillTrayRoundRect(g2, shadow, fx - size * 0.03f, fy - size * 0.04f, fw + size * 0.07f, fh + size * 0.06f, cr * 1.15f);

                // front window tile, lower-left
                using (var br = new LinearGradientBrush(
                    new RectangleF(fx, fy, fw, fh),
                    Color.FromArgb(255, 0x00, 0x78, 0xD4),
                    Color.FromArgb(255, 0x00, 0x4E, 0x8C),
                    45f))
                {
                    br.WrapMode = WrapMode.TileFlipXY;
                    FillTrayRoundRect(g2, br, fx, fy, fw, fh, cr);
                }

                // window titlebar pill on front tile
                using (var pill = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
                    FillTrayRoundRect(g2, pill, fx + size * 0.11f, fy + size * 0.12f, size * 0.28f, Math.Max(1.2f, size * 0.08f), size * 0.04f);

                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { NativeMethods.DestroyIcon(h); }
            }
        }

        // ================= state =================
        static IntPtr _hook = IntPtr.Zero;
        static IntPtr _mouseHook = IntPtr.Zero;
        static NativeMethods.HookProc _hookProc;
        static NativeMethods.HookProc _mouseHookProc;
        static Mutex _mutex;
        static StreamWriter _log;
        static bool _enabled = true;
        // The Enabled switch is a user preference, so it outlives the process.
        // Before this it lived only in memory: unticking it because of a game
        // conflict silently reverted on the next launch.
        const string SettingsKey = @"Software\AppHopper";

        static bool LoadEnabled()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    object value = key == null ? null : key.GetValue("Enabled");
                    return !(value is int) || (int)value != 0;
                }
            }
            catch { return true; }
        }

        static void SaveEnabled(bool enabled)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                    if (key != null) key.SetValue("Enabled", enabled ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { }
        }

        const int DefaultPopupDelayMs = 80;
        const int MaxPopupDelayMs = 1000;
        static int ClampPopupDelayMs(int ms) { return ms < 0 ? 0 : (ms > MaxPopupDelayMs ? MaxPopupDelayMs : ms); }

        static int LoadPopupDelayMs()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    object value = key == null ? null : key.GetValue("PopupDelayMs");
                    return value is int ? ClampPopupDelayMs((int)value) : DefaultPopupDelayMs;
                }
            }
            catch { return DefaultPopupDelayMs; }
        }

        static void SavePopupDelayMs(int ms)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                    if (key != null) key.SetValue("PopupDelayMs", ClampPopupDelayMs(ms), Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { }
        }
        static int _popupDelayMs = DefaultPopupDelayMs;
        static bool _overlayRevealed;
        static System.Windows.Forms.Timer _revealDelayTimer;
        static uint _navKeysDownMask;
        static NotifyIcon _notifyIcon;
        static bool _exitRequested;
        static bool _tabHookDown;
        static bool _tabPassedDown;
        static bool _logVerbose;
        const long MaxLogBytes = 8 * 1024 * 1024;
        static long _logBytes;
        static int _shellHookMessage;
        static readonly UIntPtr ReplayInputTag = new UIntPtr(0x41504852);
        // A tagged F24 release tests the real input chain without typing text
        // or pressing a shortcut. Our hook consumes it before application input.
        // Self-tests may run beside the installed switcher. Each process must
        // acknowledge only its own probe, never swallow another's heartbeat.
        static readonly UIntPtr HookProbeTag = new UIntPtr(unchecked(0x41504850u ^ (uint)Process.GetCurrentProcess().Id));
        static bool _hookProbeSeen;
        static long _hookProbeSentAt = -1;
        static readonly Stopwatch HookClock = Stopwatch.StartNew();
        const int HookProbeTimeoutMs = 1500;
        const int HookProbeIntervalMs = 2000;
        static long _nextHookProbeAt;
        static long _hookKeysDownSince;
        const long HookRecoveryKeysBlockMs = 2000;
        static uint _lastCheckedInputTime, _lastProbeInputTime;
        static string _hookRecoveryReason;
        static bool _hookAwaitingVerification;
        static bool _hookDesktopUnavailable;
        static int _hookGeneration;
        static int _hookGestureGeneration;
        static System.Windows.Forms.Timer _hookHealthTimer;
        static string _healthLogPath;
        static string _healthLogDirReady;
        static readonly object HealthLogLock = new object();
        static readonly Queue<string> HealthLogQueue = new Queue<string>();
        static bool _healthLogDraining;
        static readonly int ProcessId = Process.GetCurrentProcess().Id;
        const long MaxHealthLogBytes = 256 * 1024;

        // Keep disk latency off the overlay and hook thread. One writer
        // preserves record order and owns rotation across the three files.
        static void HealthLog(string message)
        {
            string path = _healthLogPath;
            if (path == null) return;
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ")
                + "pid=" + ProcessId + " " + message + Environment.NewLine;
            lock (HealthLogLock)
            {
                // Bound memory even if the disk is slow or temporarily unavailable.
                if (HealthLogQueue.Count == 256) HealthLogQueue.Dequeue();
                HealthLogQueue.Enqueue(line);
                if (_healthLogDraining) return;
                _healthLogDraining = ThreadPool.QueueUserWorkItem(delegate { DrainHealthLog(path); });
            }
        }

        static void DrainHealthLog(string path)
        {
            while (true)
            {
                string line;
                lock (HealthLogLock)
                {
                    if (HealthLogQueue.Count == 0)
                    {
                        _healthLogDraining = false;
                        Monitor.PulseAll(HealthLogLock);
                        return;
                    }
                    line = HealthLogQueue.Dequeue();
                }
                WriteHealthLog(path, line);
            }
        }

        static bool FlushHealthLog(int timeoutMs)
        {
            var elapsed = Stopwatch.StartNew();
            lock (HealthLogLock)
            {
                while (_healthLogDraining)
                {
                    int remaining = timeoutMs - (int)elapsed.ElapsedMilliseconds;
                    if (remaining <= 0) return false;
                    Monitor.Wait(HealthLogLock, remaining);
                }
                return HealthLogQueue.Count == 0;
            }
        }

        // An elevated process must not follow a planted junction, symlink
        // or hard link into appending/rotating an unrelated file. Only a
        // positively identified unsafe target drops the line; diagnostics
        // keep working when the check itself cannot run.
        static bool UnsafeLogFile(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
                using (var handle = NativeMethods.CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x80, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return false;
                    var info = new NativeMethods.BY_HANDLE_FILE_INFORMATION();
                    if (NativeMethods.GetFileInformationByHandle(handle.DangerousGetHandle(), ref info)
                        && info.NumberOfLinks > 1) return true;
                }
            }
            catch { }
            return false;
        }

        static bool UnsafeLogDirectory(string dir)
        {
            try { return (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0; }
            catch { return false; }
        }

        static void WriteHealthLog(string path, string line)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !string.Equals(_healthLogDirReady, dir, StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(dir) && UnsafeLogDirectory(dir)) return;
                    Directory.CreateDirectory(dir);
                    if (UnsafeLogDirectory(dir)) return;
                    _healthLogDirReady = dir;
                }
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && UnsafeLogDirectory(dir)) return;
                if (File.Exists(path) && UnsafeLogFile(path)) return;
                if (File.Exists(path) && new FileInfo(path).Length >= MaxHealthLogBytes)
                {
                    File.Delete(path + ".2");
                    if (File.Exists(path + ".1")) File.Move(path + ".1", path + ".2");
                    File.Move(path, path + ".1");
                }
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch (IOException) { _healthLogDirReady = null; }
            catch (UnauthorizedAccessException) { }
            catch (Exception) { } // Diagnostics must survive filesystem failures.
        }

        static void RequestHookRecovery(string reason)
        {
            _hookRecoveryReason = reason;
            _hookProbeSentAt = -1;
            _nextHookProbeAt = 0;
            _hookKeysDownSince = 0;
            HealthLog("recovery requested: " + reason);
            UpdateHookHealthTimerInterval();
        }

        static int DesiredHookHealthIntervalMs(bool hasPendingWork, uint idleMs)
        {
            if (hasPendingWork) return 250;
            if (idleMs < 10000) return 2000;
            if (idleMs < 30000) return 15000;
            return 30000;
        }

        static void UpdateHookHealthTimerInterval()
        {
            if (_hookHealthTimer == null) return;
            bool pending = _hookRecoveryReason != null || _hookAwaitingVerification
                || _hookProbeSentAt >= 0 || _hookDesktopUnavailable || _hook == IntPtr.Zero;
            uint idleMs = 0;
            if (!pending)
            {
                var li = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
                if (NativeMethods.GetLastInputInfo(ref li))
                    idleMs = unchecked((uint)Environment.TickCount - li.dwTime);
            }
            int desired = DesiredHookHealthIntervalMs(pending, idleMs);
            if (_hookHealthTimer.Interval != desired) _hookHealthTimer.Interval = desired;
        }

        static void RequestExit()
        {
            _exitRequested = true;
            Post(NativeMethods.WM_APP_EXIT);
        }

        static void PerformExit()
        {
            if (_committing) return;
            EndSession();
            if (_hookHealthTimer != null) _hookHealthTimer.Stop();
            if (_notifyIcon != null) _notifyIcon.Visible = false;
            if (_hook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
            Application.Exit();
        }

        static bool HookInputDesktopAvailable()
        {
            IntPtr desktop = NativeMethods.OpenInputDesktop(0, false, 0x0001 /*DESKTOP_READOBJECTS*/);
            if (desktop == IntPtr.Zero) return false;
            NativeMethods.CloseDesktop(desktop);
            return true;
        }

        // Only keys that can be part of a swallowed handoff (Alt, Tab,
        // Shift, Ctrl, Win) and the F24 remote trigger may defer hook
        // recovery, between a swallowed key down and its matching up.
        // Mouse buttons and unrelated keys no longer block recovery, and
        // HookHealthTick bounds even these deferrals in time.
        static readonly int[] RecoveryBlockingKeys =
        {
            NativeMethods.VK_TAB, NativeMethods.VK_MENU, NativeMethods.VK_LMENU,
            NativeMethods.VK_RMENU, NativeMethods.VK_SHIFT, NativeMethods.VK_LSHIFT,
            NativeMethods.VK_RSHIFT, NativeMethods.VK_CONTROL, NativeMethods.VK_LCONTROL,
            NativeMethods.VK_RCONTROL, NativeMethods.VK_LWIN, NativeMethods.VK_RWIN,
            NativeMethods.VK_F24
        };

        static bool HookKeysDown()
        {
            foreach (int key in RecoveryBlockingKeys)
                if ((NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0) return true;
            return false;
        }

        static bool InstallKeyboardHook(string reason)
        {
            IntPtr replacement = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL,
                _hookProc, NativeMethods.GetModuleHandle(null), 0);
            if (replacement == IntPtr.Zero)
            {
                HealthLog("hook install failed reason=" + reason + " error=" + Marshal.GetLastWin32Error());
                return false; // Preserve the old hook if the replacement failed.
            }
            IntPtr previous = _hook;
            _hook = replacement;
            if (previous != IntPtr.Zero && previous != replacement) NativeMethods.UnhookWindowsHookEx(previous);
            _hookGeneration++;
            _hookAwaitingVerification = true;
            _tabHookDown = _tabPassedDown = _pendingStart = _pendingReverse = false;
            _navKeysDownMask = 0;
            _hookKeysDownSince = 0;
            HealthLog("hook installed generation=" + _hookGeneration + " reason=" + reason + "; awaiting input callback");
            return true;
        }

        static bool SendHookProbe(long now)
        {
            var lastInput = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
            if (NativeMethods.GetLastInputInfo(ref lastInput)) _lastCheckedInputTime = lastInput.dwTime;
            var input = KeyInput(0x87 /*VK_F24*/, true);
            input.data.keyboard.dwExtraInfo = HookProbeTag;
            _lastProbeInputTime = unchecked((uint)Environment.TickCount);
            input.data.keyboard.time = _lastProbeInputTime;
            _hookProbeSeen = false;
            _hookProbeSentAt = now;
            if (NativeMethods.SendInput(1, new NativeMethods.INPUT[] { input }, Marshal.SizeOf(typeof(NativeMethods.INPUT))) == 1)
                return true;
            _hookProbeSentAt = -1;
            return false;
        }

        static void HookHealthTick(long now)
        {
            if (_exitRequested || !_enabled || _session || _committing) return;
            if (!HookInputDesktopAvailable())
            {
                if (!_hookDesktopUnavailable) HealthLog("input desktop unavailable; health checks paused");
                _hookDesktopUnavailable = true;
                _hookProbeSentAt = -1;
                return;
            }
            if (_hookDesktopUnavailable)
            {
                _hookDesktopUnavailable = false;
                RequestHookRecovery("input desktop available again");
            }
            if (HookKeysDown())
            {
                if (_hookKeysDownSince == 0) _hookKeysDownSince = now;
                if (now - _hookKeysDownSince < HookRecoveryKeysBlockMs) return;
                HealthLog("hook recovery proceeding despite keys held down");
                _hookKeysDownSince = now;
            }
            else _hookKeysDownSince = 0;
            if (_hookProbeSentAt >= 0)
            {
                if (_hookProbeSeen)
                {
                    if (_hookAwaitingVerification)
                        HealthLog("hook input verified generation=" + _hookGeneration);
                    _hookAwaitingVerification = false;
                    _hookProbeSentAt = -1;
                    _nextHookProbeAt = now + HookProbeIntervalMs;
                }
                else if (now - _hookProbeSentAt >= HookProbeTimeoutMs)
                {
                    HealthLog("hook input probe timed out generation=" + _hookGeneration);
                    _hookRecoveryReason = "input callback missing";
                    _hookProbeSentAt = -1;
                    _nextHookProbeAt = now;
                }
                else return;
            }
            if (now < _nextHookProbeAt) return;
            if (_hook != IntPtr.Zero && _hookRecoveryReason == null && !_hookAwaitingVerification)
            {
                var lastInput = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
                if (!NativeMethods.GetLastInputInfo(ref lastInput)
                    || !HookInputNeedsProbe(lastInput.dwTime)) return;
            }
            if (_hook == IntPtr.Zero || _hookRecoveryReason != null)
            {
                if (!InstallKeyboardHook(_hookRecoveryReason ?? "missing hook"))
                {
                    _nextHookProbeAt = now + 5000;
                    return;
                }
                _hookRecoveryReason = null;
            }
            _nextHookProbeAt = now + HookProbeIntervalMs;
            if (!SendHookProbe(now))
                HealthLog("hook input probe blocked error=" + Marshal.GetLastWin32Error() + "; will retry");
        }

        static bool HookInputNeedsProbe(uint lastInputTime)
        {
            // Never let our own probe schedule another probe. In particular,
            // an idle machine must remain idle for screen lock/sleep purposes.
            return lastInputTime != _lastCheckedInputTime && lastInputTime != _lastProbeInputTime;
        }

        static PanelForm _panel;
        static ChromeForm _chrome;
        static MsgForm _msg;

        static List<AppEntry> _apps = new List<AppEntry>();
        static List<IntPtr> _thumbs = new List<IntPtr>();
        static bool _session;
        // Freeze the current application for the whole overlay session. Live
        // refresh must not read a transient foreground change and re-admit the
        // current application's sibling windows.
        static IntPtr _sessionForeground;
        static string _sessionForegroundExe;
        // Commit/Cancel teardown in progress: a second trigger pumped in via
        // Application.DoEvents (watchdog tick / queued WM_APP_COMMIT) must
        // no-op instead of running a nested Commit to completion - the nested
        // one activated the target, the outer one then failed its retries and
        // handed the foreground back to the source ("To Do stays in front").
        static bool _committing;
        // Key of the card the mouse click landed on, captured when the click is
        // handled. The posted message is dispatched later, and the 120 ms live
        // refresh can reorder the list in between; resolving by key makes a
        // click always commit the card the user actually clicked.
        static string _pendingCommitKey;
        static int _index;
        static int _pageStart;
        static Logic.OverlayLayout _layout;
        static NativeMethods.RECT _panelRect;
        static NativeMethods.RECT _work;    // work area of the monitor the overlay lives on
        static double _scale = 1.0;
        // Persistent layered chrome surface and cached GDI+ drawing objects.
        // Reused across sessions and Tab repaints on the UI thread to avoid
        // reallocating 32bpp DIBs, card geometry paths, fonts, and scaled
        // icon bitmaps on every keypress.
        struct ChromeCard
        {
            public string Title;
            public Icon Icon;
            public bool HasThumbnail;
        }

        sealed class ChromeSurfaceSlot
        {
            public IntPtr Dib;
            public IntPtr Bits;
            public IntPtr MemDc;
            public IntPtr OldObj;
            public Bitmap Bmp;
            public Graphics G;
            public int W;
            public int H;
            public IntPtr RingBackup;
            public long RingBackupCap;
            public NativeMethods.RECT RingBackupRect;
            public bool PageValid;
            public readonly List<ChromeCard> Cards = new List<ChromeCard>();
            public int PageStart;
            public int PageSize;
            public int PageColumns;
            public int TotalPages;
            public double PageScale;
            public bool PageLight;
            public Color PageAccent;
            public int DrawnIndex = -1;
            public long LastUsedSeq;
        }

        static readonly ChromeSurfaceSlot[] _chromeSlots = { new ChromeSurfaceSlot(), new ChromeSurfaceSlot() };
        static ChromeSurfaceSlot _activeChrome = _chromeSlots[0];
        static ChromeSurfaceSlot _submittedChromeSlot;
        static long _chromeSlotSeq;

        static IntPtr _chromeDib { get { return _activeChrome.Dib; } set { _activeChrome.Dib = value; } }
        static IntPtr _chromeBits { get { return _activeChrome.Bits; } set { _activeChrome.Bits = value; } }
        static IntPtr _chromeMemDc { get { return _activeChrome.MemDc; } set { _activeChrome.MemDc = value; } }
        static IntPtr _chromeOldObj { get { return _activeChrome.OldObj; } set { _activeChrome.OldObj = value; } }
        static Bitmap _chromeBmp { get { return _activeChrome.Bmp; } set { _activeChrome.Bmp = value; } }
        static Graphics _chromeG { get { return _activeChrome.G; } set { _activeChrome.G = value; } }
        static int _chromeW { get { return _activeChrome.W; } set { _activeChrome.W = value; } }
        static int _chromeH { get { return _activeChrome.H; } set { _activeChrome.H = value; } }
        static IntPtr _ringBackup { get { return _activeChrome.RingBackup; } set { _activeChrome.RingBackup = value; } }
        static long _ringBackupCap { get { return _activeChrome.RingBackupCap; } set { _activeChrome.RingBackupCap = value; } }
        static NativeMethods.RECT _ringBackupRect { get { return _activeChrome.RingBackupRect; } set { _activeChrome.RingBackupRect = value; } }
        static bool _chromePageValid { get { return _activeChrome.PageValid; } set { _activeChrome.PageValid = value; } }
        static List<ChromeCard> _chromeCards { get { return _activeChrome.Cards; } }
        static int _chromePageStart { get { return _activeChrome.PageStart; } set { _activeChrome.PageStart = value; } }
        static int _chromePageSize { get { return _activeChrome.PageSize; } set { _activeChrome.PageSize = value; } }
        static int _chromePageColumns { get { return _activeChrome.PageColumns; } set { _activeChrome.PageColumns = value; } }
        static int _chromeTotalPages { get { return _activeChrome.TotalPages; } set { _activeChrome.TotalPages = value; } }
        static double _chromePageScale { get { return _activeChrome.PageScale; } set { _activeChrome.PageScale = value; } }
        static bool _chromePageLight { get { return _activeChrome.PageLight; } set { _activeChrome.PageLight = value; } }
        static Color _chromePageAccent { get { return _activeChrome.PageAccent; } set { _activeChrome.PageAccent = value; } }
        static int _chromeDrawnIndex { get { return _activeChrome.DrawnIndex; } set { _activeChrome.DrawnIndex = value; } }
        static bool _chromeSubmittedOnce;
        static IntPtr _chromeSubmittedHwnd;
        static int _chromeSubmittedX, _chromeSubmittedY, _chromeSubmittedW, _chromeSubmittedH;

        struct HeaderCacheKey : IEquatable<HeaderCacheKey>
        {
            public string Title;
            public Icon Icon;
            public int Width;
            public int Height;
            public int IconSize;
            public int FontPx;
            public bool Light;

            public bool Equals(HeaderCacheKey other)
            {
                return Width == other.Width && Height == other.Height
                    && IconSize == other.IconSize && FontPx == other.FontPx && Light == other.Light
                    && object.ReferenceEquals(Icon, other.Icon)
                    && string.Equals(Title, other.Title, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) { return obj is HeaderCacheKey && Equals((HeaderCacheKey)obj); }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Title != null ? StringComparer.Ordinal.GetHashCode(Title) : 0;
                    h = (h * 397) ^ (Icon != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Icon) : 0);
                    h = (h * 397) ^ Width;
                    h = (h * 397) ^ Height;
                    h = (h * 397) ^ IconSize;
                    h = (h * 397) ^ FontPx;
                    h = (h * 397) ^ (Light ? 1 : 0);
                    return h;
                }
            }
        }

        const int MaxHeaderBitmapCacheEntries = 64;
        static readonly Dictionary<HeaderCacheKey, Bitmap> _headerBitmapCache = new Dictionary<HeaderCacheKey, Bitmap>();
        static readonly Queue<HeaderCacheKey> _headerBitmapOrder = new Queue<HeaderCacheKey>();

        static void ClearHeaderBitmapCache()
        {
            foreach (var kv in _headerBitmapCache)
                if (kv.Value != null) kv.Value.Dispose();
            _headerBitmapCache.Clear();
            _headerBitmapOrder.Clear();
        }

        static void RemoveHeaderBitmapsForIcon(Icon icon)
        {
            if (icon == null || _headerBitmapCache.Count == 0) return;
            var toRemove = new List<HeaderCacheKey>();
            foreach (var kv in _headerBitmapCache)
                if (object.ReferenceEquals(kv.Key.Icon, icon)) toRemove.Add(kv.Key);
            for (int i = 0; i < toRemove.Count; i++)
            {
                Bitmap bmp;
                if (_headerBitmapCache.TryGetValue(toRemove[i], out bmp))
                {
                    _headerBitmapCache.Remove(toRemove[i]);
                    if (bmp != null) bmp.Dispose();
                }
            }
        }

        static bool _sessionLight;
        static Color _sessionAccent;
        static Font _headerFont;
        static int _cachedFontPx;
        static SolidBrush _headerBrush;
        static Color _cachedHeaderColor;
        static Pen _panelStrokePen, _focusShadowPen, _focusAccentPen;
        static Color _cachedPanelStrokeColor, _cachedFocusShadowColor, _cachedFocusAccentColor;
        static int _cachedPanelStrokeW, _cachedFocusShadowW, _cachedFocusAccentW;
        static GraphicsPath _panelPath;
        static int _cachedPanelPathW, _cachedPanelPathH, _cachedPanelPathR;
        static readonly StringFormat _headerFormat = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
        static readonly StringFormat _pageFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Far };

        static Bitmap _cardSolidTemplate, _cardThumbTemplate;
        static int _tplTileW, _tplTileH, _tplHeaderH, _tplRadius, _tplPvInset, _tplStrokeW, _tplPad;
        static bool _tplLight;

        static bool _panelHasBounds, _panelHasRgn, _panelHasBg;
        static int _panelAppliedX, _panelAppliedY, _panelAppliedW, _panelAppliedH;
        static int _panelRgnW, _panelRgnH, _panelRgnCorner;
        static Color _panelBg;

        static int _moveCount;
        static long _moveTotalTicks, _moveMaxTicks;
        // Polls for windows that disappeared while the overlay is up. Only
        // runs during a session; see RefreshTick.
        static System.Windows.Forms.Timer _refreshTimer;
        static System.Windows.Forms.Timer _sessionWatchdog;

        // Human-facing version, read from the assembly attribute.
        // [assembly: AssemblyInformationalVersion] attribute at the top of
        // this file - one literal per release, consumed everywhere.
        static readonly string AppVersion = InitVersion();

        static string InitVersion()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var attr = Attribute.GetCustomAttribute(asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute))
                as System.Reflection.AssemblyInformationalVersionAttribute;
            return attr != null ? attr.InformationalVersion : asm.GetName().Version.ToString(3);
        }

        static string LogText(string text)
        {
            if (!_logVerbose) return "<redacted>";
            return (text ?? "").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        static void Log(string msg)
        {
            if (_log == null) return;
            try
            {
                string line = DateTime.Now.ToString("HH:mm:ss.fff ") + msg;
                long bytes = _log.Encoding.GetByteCount(line) + _log.Encoding.GetByteCount(_log.NewLine);
                if (_logBytes + bytes > MaxLogBytes) return;
                _log.WriteLine(line);
                _log.Flush();
                _logBytes += bytes;
            }
            catch
            {
                try { _log.BaseStream.Dispose(); } catch { } // Do not retry a partial buffered write.
                _log = null;  // A partial write cannot be safely counted; stop logging.
            }
        }

        // The system timestamp of the physical keystroke that opened a session.
        // KBDLLHOOKSTRUCT.time and GetTickCount share a clock (measured delta
        // 1-18 ms on this machine; GetMessageTime is 0 inside a hook callback
        // and is therefore unusable here), so the difference between the two
        // gives the one span nothing inside StartSession can see: how long the
        // keypress waited before our own code got to it. An idle process being
        // paged back in, or a low-level hook stalled by a slow callback, shows
        // up here and nowhere else.
        static uint _hookEventTime;

        static bool Post(int m) { return PostAt(m, 0); }
        static bool PostAt(int m, int i)
        {
            return _msg != null && !_msg.IsDisposed && _msg.IsHandleCreated
                && NativeMethods.PostMessageW(_msg.Handle, (uint)m, (IntPtr)i, IntPtr.Zero);
        }

        static NativeMethods.INPUT KeyInput(int key, bool up)
        {
            var input = new NativeMethods.INPUT();
            input.type = NativeMethods.INPUT_KEYBOARD;
            input.data.keyboard.wVk = (ushort)key;
            input.data.keyboard.dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0;
            input.data.keyboard.dwExtraInfo = ReplayInputTag;
            return input;
        }

        static NativeMethods.INPUT[] NativeTabInputs(bool addAlt, bool addShift)
        {
            var inputs = new NativeMethods.INPUT[2 + (addAlt ? 2 : 0) + (addShift ? 2 : 0)];
            int i = 0;
            if (addAlt) inputs[i++] = KeyInput(NativeMethods.VK_MENU, false);
            if (addShift) inputs[i++] = KeyInput(NativeMethods.VK_SHIFT, false);
            inputs[i++] = KeyInput(NativeMethods.VK_TAB, false);
            inputs[i++] = KeyInput(NativeMethods.VK_TAB, true);
            if (addShift) inputs[i++] = KeyInput(NativeMethods.VK_SHIFT, true);
            if (addAlt) inputs[i++] = KeyInput(NativeMethods.VK_MENU, true);
            return inputs;
        }

        // Recover only keys still down in the prefix actually inserted by
        // SendInput. Never release a modifier whose down was not inserted.
        static NativeMethods.INPUT[] ReplayReleases(NativeMethods.INPUT[] inputs, uint sent)
        {
            bool alt = false, shift = false, tab = false;
            for (int i = 0; i < sent; i++)
            {
                var key = inputs[i].data.keyboard;
                bool down = (key.dwFlags & NativeMethods.KEYEVENTF_KEYUP) == 0;
                if (key.wVk == NativeMethods.VK_MENU) alt = down;
                if (key.wVk == NativeMethods.VK_SHIFT) shift = down;
                if (key.wVk == NativeMethods.VK_TAB) tab = down;
            }
            int count = (alt ? 1 : 0) + (shift ? 1 : 0) + (tab ? 1 : 0);
            if (count == 0) return null;
            var releases = new NativeMethods.INPUT[count];
            int next = 0;
            if (tab) releases[next++] = KeyInput(NativeMethods.VK_TAB, true);
            if (shift) releases[next++] = KeyInput(NativeMethods.VK_SHIFT, true);
            if (alt) releases[next++] = KeyInput(NativeMethods.VK_MENU, true);
            return releases;
        }

        // Reconstruct a quick tap if Alt was released while startup ran.
        // Release only modifiers introduced here; never swallow physical Alt-up.
        static void ReplayNativeTab(bool reverse)
        {
            bool addAlt = !AltDown();
            bool addShift = reverse && (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) == 0;
            NativeMethods.INPUT[] inputs = NativeTabInputs(addAlt, addShift);
            int size = Marshal.SizeOf(typeof(NativeMethods.INPUT));
            uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, size);
            Log("alt+tab fallback: native replay " + (sent == inputs.Length ? "ok" : "FAILED")
                + " reverse=" + reverse);
            if (sent > 0 && sent < inputs.Length)
            {
                NativeMethods.INPUT[] releases = ReplayReleases(inputs, sent);
                if (releases != null)
                {
                    uint released = NativeMethods.SendInput((uint)releases.Length, releases, size);
                    Log("alt+tab fallback: partial-input cleanup " + (released == releases.Length ? "ok" : "FAILED"));
                }
            }
        }

        // ================= windows =================
        class MsgForm : Form
        {
            public MsgForm() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; Opacity = 0; }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE; return cp; }
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x02B1 /*WM_WTSSESSION_CHANGE*/)
                {
                    _windowStateEpoch++;
                    InvalidateOverlayCache();
                    RequestHookRecovery("session change " + m.WParam.ToInt32());
                    ReconcileForeground(true);
                }
                else if (m.Msg == 0x007E /*WM_DISPLAYCHANGE*/)
                {
                    _windowStateEpoch++;
                    InvalidateOverlayCache();
                    RequestHookRecovery("display change");
                    ReconcileForeground(true);
                }
                else if (m.Msg == 0x0218 /*WM_POWERBROADCAST*/
                    && (m.WParam.ToInt32() == 7 || m.WParam.ToInt32() == 18))
                {
                    _windowStateEpoch++;
                    InvalidateOverlayCache();
                    RequestHookRecovery("resume");
                    ReconcileForeground(true);
                }
                else if (m.Msg == 0x001A /*WM_SETTINGCHANGE*/
                    || m.Msg == 0x031A /*WM_DWMCOLORIZATIONCOLORCHANGED*/)
                {
                    // Personalization changes: the cached light-theme and
                    // accent values are now stale, and the chrome templates
                    // keyed on them must be rebuilt on the next paint.
                    InvalidateThemeCache();
                    InvalidateOverlayCache();
                }
                if (_shellHookMessage != 0 && m.Msg == _shellHookMessage && m.WParam == new IntPtr(0x8006))
                    Log("shell flash hwnd=0x" + m.LParam.ToInt64().ToString("X")
                        + " fg=0x" + NativeMethods.GetForegroundWindow().ToInt64().ToString("X"));
                if (m.Msg >= NativeMethods.WM_APP_START && m.Msg <= NativeMethods.WM_APP_LAST) { HandleAppMsg(m.Msg, m.WParam); return; }
                base.WndProc(ref m);
            }
        }

        // opaque rounded panel hosting the live DWM thumbnails (thumbHost role)
        //
        // Both overlay windows show without activation. Input arrives through
        // low-level hooks, not through keyboard focus on either window.
        class PanelForm : Form
        {
            public PanelForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST; return cp; }
            }
        }

        // layered chrome on top of the panel (cards, headers, focus ring, pages)
        class ChromeForm : Form
        {
            public ChromeForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_LAYERED; return cp; }
            }
        }

        // ================= enumeration =================
        struct PidExeCacheEntry
        {
            public long CreationTime;
            public string Exe;
            public long LastVerifiedMs;
        }

        class TrackedWindow
        {
            public IntPtr Hwnd;
            public uint Pid;
            public uint Tid;
            public string ClassName;
            public string Exe;
            public int Cloak;
            public bool CloakValid;
            public bool OnCurrentDesktop;
            public bool DesktopValid;
            public int Epoch;
            public string Title;
            public bool TitleDirty;
            public long VerifiedAtMs;
        }

        const int MaxPidExeCacheEntries = 512;
        static readonly Dictionary<uint, PidExeCacheEntry> _pidExeCache = new Dictionary<uint, PidExeCacheEntry>();
        static readonly Queue<uint> _pidExeCacheOrder = new Queue<uint>();
        static readonly Dictionary<IntPtr, TrackedWindow> _windowTable = new Dictionary<IntPtr, TrackedWindow>();
        static readonly IntPtr[] _windowEventHooks = new IntPtr[4];
        static NativeMethods.WinEventProc _windowEventCallback;
        static bool _windowEventsInstalled;
        static int _windowStateEpoch;

        static string ExePathOfPid(uint pid)
        {
            return ExePathOfPidCached(pid, false);
        }

        static string ExePathOfPidCached(uint pid, bool trustedLiveWindow)
        {
            if (pid == 0) return null;
            PidExeCacheEntry cached;
            if (trustedLiveWindow && _pidExeCache.TryGetValue(pid, out cached) && cached.Exe != null)
                return cached.Exe;

            IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
            {
                _pidExeCache.Remove(pid);
                return null;
            }
            try
            {
                long creation = 0, exitT, kernelT, userT;
                bool hasTimes = NativeMethods.GetProcessTimes(h, out creation, out exitT, out kernelT, out userT);
                long nowMs = HookClock.ElapsedMilliseconds;
                if (hasTimes && _pidExeCache.TryGetValue(pid, out cached) && cached.CreationTime == creation)
                {
                    cached.LastVerifiedMs = nowMs;
                    _pidExeCache[pid] = cached;
                    return cached.Exe;
                }
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                string exe = null;
                if (NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref size) && size > 0)
                    exe = sb.ToString(0, size);
                if (exe != null && hasTimes)
                {
                    if (!_pidExeCache.ContainsKey(pid))
                    {
                        while (_pidExeCache.Count >= MaxPidExeCacheEntries && _pidExeCacheOrder.Count > 0)
                        {
                            uint oldPid = _pidExeCacheOrder.Dequeue();
                            _pidExeCache.Remove(oldPid);
                        }
                        _pidExeCacheOrder.Enqueue(pid);
                    }
                    _pidExeCache[pid] = new PidExeCacheEntry { CreationTime = creation, Exe = exe, LastVerifiedMs = nowMs };
                }
                return exe;
            }
            finally { NativeMethods.CloseHandle(h); }
        }

        static string ClassNameOfRaw(IntPtr hwnd)
        {
            var c = new StringBuilder(64);
            NativeMethods.GetClassNameW(hwnd, c, c.Capacity);
            return c.ToString();
        }

        static TrackedWindow TrackWindowEntry(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            uint pid;
            uint tid = NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (tid == 0 || pid == 0) return null;
            TrackedWindow tw;
            if (!_windowTable.TryGetValue(hwnd, out tw) || tw.Pid != pid || tw.Tid != tid)
            {
                tw = new TrackedWindow { Hwnd = hwnd, Pid = pid, Tid = tid, TitleDirty = true };
                _windowTable[hwnd] = tw;
            }
            return tw;
        }

        static void PruneWindowTable()
        {
            if (_windowTable.Count <= 256) return;
            var dead = new List<IntPtr>();
            foreach (var kv in _windowTable)
                if (!NativeMethods.IsWindow(kv.Key)) dead.Add(kv.Key);
            for (int i = 0; i < dead.Count; i++) _windowTable.Remove(dead[i]);
        }

        static void OnWindowEvent(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime)
        {
            try
            {
                if (eventType == NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH)
                {
                    _windowStateEpoch++;
                    return;
                }
                if (objectId != NativeMethods.OBJID_WINDOW || childId != NativeMethods.CHILDID_SELF || hwnd == IntPtr.Zero)
                    return;
                if (eventType == NativeMethods.EVENT_OBJECT_DESTROY)
                {
                    _windowTable.Remove(hwnd);
                    return;
                }
                TrackedWindow tw;
                if (!_windowTable.TryGetValue(hwnd, out tw)) return;
                if (eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
                {
                    tw.TitleDirty = true;
                    return;
                }
                if (eventType == NativeMethods.EVENT_OBJECT_HIDE)
                {
                    tw.CloakValid = false;
                    tw.DesktopValid = false;
                    return;
                }
                if (eventType == NativeMethods.EVENT_OBJECT_CREATE || eventType == NativeMethods.EVENT_OBJECT_SHOW)
                {
                    tw.CloakValid = false;
                    tw.DesktopValid = false;
                    tw.TitleDirty = true;
                    return;
                }
                if (eventType == NativeMethods.EVENT_OBJECT_CLOAKED || eventType == NativeMethods.EVENT_OBJECT_UNCLOAKED)
                {
                    tw.CloakValid = false;
                    tw.DesktopValid = false;
                    if (tw.ClassName == ClassAppFrame) tw.Exe = null;
                }
            }
            catch (Exception) { }
        }

        static void InstallWindowEventHooks()
        {
            _windowEventCallback = OnWindowEvent;
            uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
            _windowEventHooks[0] = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_CREATE,
                NativeMethods.EVENT_OBJECT_HIDE, IntPtr.Zero, _windowEventCallback, 0, 0, flags);
            _windowEventHooks[1] = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_NAMECHANGE,
                NativeMethods.EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _windowEventCallback, 0, 0, flags);
            _windowEventHooks[2] = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_CLOAKED,
                NativeMethods.EVENT_OBJECT_UNCLOAKED, IntPtr.Zero, _windowEventCallback, 0, 0, flags);
            _windowEventHooks[3] = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH,
                NativeMethods.EVENT_SYSTEM_DESKTOPSWITCH, IntPtr.Zero, _windowEventCallback, 0, 0, flags);
            _windowEventsInstalled = _windowEventHooks[0] != IntPtr.Zero
                && _windowEventHooks[1] != IntPtr.Zero
                && _windowEventHooks[2] != IntPtr.Zero
                && _windowEventHooks[3] != IntPtr.Zero;
            HealthLog("window event hooks installed=" + _windowEventsInstalled);
        }

        static void UninstallWindowEventHooks()
        {
            for (int i = 0; i < _windowEventHooks.Length; i++)
            {
                if (_windowEventHooks[i] != IntPtr.Zero)
                {
                    try { NativeMethods.UnhookWinEvent(_windowEventHooks[i]); } catch { }
                    _windowEventHooks[i] = IntPtr.Zero;
                }
            }
            _windowEventsInstalled = false;
            _windowEventCallback = null;
        }

        static string ClassNameOf(IntPtr hwnd)
        {
            TrackedWindow tw;
            if (_windowTable.TryGetValue(hwnd, out tw) && tw.ClassName != null)
            {
                uint pid;
                uint tid = NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (tid == tw.Tid && pid == tw.Pid) return tw.ClassName;
            }
            string cn = ClassNameOfRaw(hwnd);
            if (_windowTable.TryGetValue(hwnd, out tw) && tw.ClassName == null)
                tw.ClassName = cn;
            return cn;
        }

        static string WindowExe(IntPtr hwnd)
        {
            // Memoised for the duration of one enumeration: the eligibility
            // predicate and the caller both need it, and OpenProcess +
            // QueryFullProcessImageName is the most expensive call in the
            // whole hot path (it runs for every top-level window on every
            // Alt+Tab). Cleared by EnumerateEntries.
            if (!_exeMemoActive) return WindowExeCore(hwnd);
            string memo;
            if (_exeMemo.TryGetValue(hwnd, out memo)) return memo;
            string exe = WindowExeCore(hwnd);
            _exeMemo[hwnd] = exe;
            return exe;
        }

        static Dictionary<IntPtr, string> _exeMemo = new Dictionary<IntPtr, string>();
        static bool _exeMemoActive;

        static string WindowExeCore(IntPtr hwnd)
        {
            uint pid;
            uint tid = NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || tid == 0) return null;
            TrackedWindow tw;
            bool trackedMatch = _windowTable.TryGetValue(hwnd, out tw) && tw.Pid == pid && tw.Tid == tid;
            if (trackedMatch && tw.Exe != null && tw.ClassName != ClassAppFrame)
                return tw.Exe;
            string exe = ExePathOfPidCached(pid, trackedMatch);
            if (exe != null && exe.EndsWith("applicationframehost.exe", StringComparison.OrdinalIgnoreCase))
            {
                // A UWP frame is only a shell: attribute it to the app that owns
                // the CoreWindow it hosts.
                IntPtr child = UwpCoreWindowOf(hwnd);
                if (child != IntPtr.Zero)
                {
                    uint cpid;
                    NativeMethods.GetWindowThreadProcessId(child, out cpid);
                    string cexe = ExePathOfPidCached(cpid, false);
                    if (cexe != null) return cexe;
                }
                return null;
            }
            if (trackedMatch && exe != null) tw.Exe = exe;
            return exe;
        }

        // The CoreWindow is a child of the frame while the app runs. Once it
        // suspends the window tree is torn down and Windows keeps only a
        // top-level CoreWindow carrying the same title. Title is only a
        // last-resort key here: the candidate must belong to another process
        // than ApplicationFrameHost and the match must be unique.
        static IntPtr UwpCoreWindowOf(IntPtr frame)
        {
            uint hostPid;
            NativeMethods.GetWindowThreadProcessId(frame, out hostPid);
            IntPtr child = FindUniqueChildCoreWindow(frame, hostPid);
            if (child != IntPtr.Zero) return child;
            return FindTopLevelCoreWindowByTitle(GetWindowTitle(frame), hostPid);
        }

        // The CoreWindow is hosted by a DIFFERENT process than the frame -
        // ApplicationFrameHost is only the shell - so a child owned by the
        // frame's own process is never it. Requiring the match to be unique
        // keeps a stray helper window from being mistaken for the app.
        // (Replaces a plain "first child of this class" lookup.)
        static IntPtr FindUniqueChildCoreWindow(IntPtr frame, uint hostPid)
        {
            IntPtr found = IntPtr.Zero;
            int count = 0;
            NativeMethods.EnumChildWindows(frame, delegate(IntPtr h, IntPtr lp)
            {
                var sb = new StringBuilder(64);
                NativeMethods.GetClassNameW(h, sb, sb.Capacity);
                if (sb.ToString() != ClassCoreWindow) return true;
                uint pid;
                NativeMethods.GetWindowThreadProcessId(h, out pid);
                if (pid == 0 || pid == hostPid) return true;
                found = h;
                count++;
                return true;
            }, IntPtr.Zero);
            return count == 1 ? found : IntPtr.Zero;
        }

        // Reverse lookup: GetForegroundWindow() reports a UWP app's CoreWindow
        // just as often as its frame, and only the frame is in the cycle.
        // The title match must be unique, or a frame that merely shares a
        // title with an unrelated one would be picked.
        static IntPtr UwpFrameOf(IntPtr coreWindow)
        {
            IntPtr p = NativeMethods.GetParent(coreWindow);
            if (p != IntPtr.Zero && ClassNameOf(p) == ClassAppFrame) return p;
            string title = GetWindowTitle(coreWindow);
            if (string.IsNullOrEmpty(title)) return IntPtr.Zero;
            IntPtr found = IntPtr.Zero;
            int count = 0;
            NativeMethods.EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                if (ClassNameOf(h) != ClassAppFrame) return true;
                if (GetWindowTitle(h) != title) return true;
                found = h;
                count++;
                return true;
            }, IntPtr.Zero);
            return count == 1 ? found : IntPtr.Zero;
        }

        const string ClassCoreWindow = "Windows.UI.Core.CoreWindow";
        const string ClassAppFrame = "ApplicationFrameWindow";

        // The classic native Alt-Tab owner-chain walk (Raymond Chen /
        // PowerToys AltWindowCycle): root owner, then GetLastActivePopup
        // until it stops changing or turns visible. Single implementation
        // shared by RepresentativeOf and the eligibility predicate - the
        // logic used to live in three drifting copies.
        //
        // The root is walked with GetWindow(GW_OWNER), NOT GetAncestor(
        // GA_ROOTOWNER): measured on this machine, GA_ROOTOWNER stops at the
        // window itself when the only link to the root is ownership - a
        // file dialog reported itself as its own root, which silently disabled
        // the entire walk and let the dialog pass as its own chain (showing up
        // as a duplicate entry next to its own main window).
        static IntPtr OwnerChainRoot(IntPtr hwnd)
        {
            IntPtr root = hwnd;
            // Owner chains are acyclic; the cap is pure paranoia.
            for (int hops = 0; hops < 32; hops++)
            {
                IntPtr o = NativeMethods.GetWindow(root, NativeMethods.GW_OWNER);
                if (o == IntPtr.Zero) break;
                root = o;
            }
            return root;
        }

        static IntPtr OwnerChainRepresentative(IntPtr hwnd)
        {
            IntPtr walk = OwnerChainRoot(hwnd);
            for (; ; )
            {
                IntPtr pop = NativeMethods.GetLastActivePopup(walk);
                if (pop == walk) break;
                if (NativeMethods.IsWindowVisible(pop)) break;
                walk = pop;
            }
            return walk;
        }

        // Map any window onto the window that stands for it in the cycle: the
        // UWP CoreWindow<->frame pairing plus the owner-chain walk (a group
        // whose main window is minimized is represented by its visible owned
        // popup).
        static IntPtr RepresentativeOf(IntPtr hwnd)
        {
            if (ClassNameOf(hwnd) == ClassCoreWindow)
            {
                IntPtr frame = UwpFrameOf(hwnd);
                if (frame != IntPtr.Zero) hwnd = frame;
            }
            return OwnerChainRepresentative(hwnd);
        }

        // The window that owns slot 0. A modal dialog can be the foreground
        // while being excluded from the cycle as an owned popup; pinning the
        // dialog itself found no entry, so every window of that application was
        // then skipped as a "sibling of the current one" and the app vanished
        // from its own cycle. The presentable root is what the user is in.
        // A CoreWindow foreground has no presentable root, so it is unchanged.
        static IntPtr EntryHandleForForeground(IntPtr fg)
        {
            if (fg == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = OwnerChainRoot(fg);
            if (root == IntPtr.Zero || root == fg) return fg;
            if (AltTabIneligibilityReason(fg) == null) return fg;
            return AltTabIneligibilityReason(root) == null ? root : fg;
        }

        // Normalize a raw foreground window onto the handle that represents it
        // in the switcher cycle (UWP frame, visible owned-popup representative,
        // or the presentable owner-chain root for a modal dialog).
        static IntPtr NormalizeForeground(IntPtr raw)
        {
            if (raw == IntPtr.Zero) return IntPtr.Zero;
            IntPtr fg = RepresentativeOf(raw);
            if (fg == IntPtr.Zero || !NativeMethods.IsWindowVisible(fg)) fg = raw;
            return EntryHandleForForeground(fg);
        }

        static string GetWindowTitle(IntPtr hwnd)
        {
            var t = new StringBuilder(256);
            NativeMethods.GetWindowTextW(hwnd, t, 256);
            return t.ToString();
        }

        // Title alone is a weak key, so the candidate must (a) not belong to
        // the frame's own process (ApplicationFrameHost is only the shell) and
        // (b) be the unique match; otherwise a frame that merely shares a title
        // with something unrelated would be picked.
        static IntPtr FindTopLevelCoreWindowByTitle(string title, uint excludedPid)
        {
            if (string.IsNullOrEmpty(title)) return IntPtr.Zero;
            IntPtr found = IntPtr.Zero;
            int count = 0;
            NativeMethods.EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                var cls = new StringBuilder(64);
                NativeMethods.GetClassNameW(h, cls, 64);
                if (cls.ToString() != ClassCoreWindow) return true;
                if (GetWindowTitle(h) != title) return true;
                uint pid;
                NativeMethods.GetWindowThreadProcessId(h, out pid);
                if (pid == 0 || pid == excludedPid) return true;
                found = h;
                count++;
                return true;
            }, IntPtr.Zero);
            return count == 1 ? found : IntPtr.Zero;
        }

        static int WindowCloak(IntPtr hwnd)
        {
            int cloak;
            return NativeMethods.DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, out cloak, 4) == 0 ? cloak : 0;
        }

        static bool IsCloaked(IntPtr hwnd) { return WindowCloak(hwnd) != 0; }

        static bool HasDisqualifyingCloak(IntPtr hwnd)
        {
            int cloak = WindowCloak(hwnd);
            if (cloak == 0) return false;
            // A recent window may be marked shell-cloaked on this desktop (e.g. a
            // suspended UWP replacement frame or a transient DWM shell cloak).
            // An app-cloaked classic window is explicitly hidden by its app.
            if (cloak != 2 /* DWM_CLOAKED_SHELL */ && ClassNameOf(hwnd) != ClassAppFrame) return true;
            return !WasRecentlyForeground(hwnd) || !OnCurrentDesktop(hwnd, false);
        }

        // A layered window with alpha 0 is "visible" and uncloaked but shows
        // nothing, so it must not take a slot in the cycle.
        static bool IsAlphaInvisible(IntPtr hwnd)
        {
            int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((ex & NativeMethods.WS_EX_LAYERED) == 0) return false;
            int crKey; byte alpha; int flags;
            if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out crKey, out alpha, out flags)) return false;
            // A LWA_COLORKEY-only window leaves bAlpha unspecified; a zero
            // alpha only means "nothing to show" when LWA_ALPHA is set.
            return (flags & NativeMethods.LWA_ALPHA) != 0 && alpha == 0;
        }

        // The classic native Alt-Tab predicate (Raymond Chen / PowerToys
        // AltWindowCycle) plus this app's extra exclusions, as a SINGLE
        // predicate that reports why a top-level window is left out of the
        // cycle (null = it participates). The merged form serves both the
        // filter and the log so they can never diverge.
        //
        // Uncached entry point for single-window probes and the self-tests.
        // The owner-chain rule itself lives in EligibilityMemoized below, so
        // this and the production filter share one implementation and can
        // never drift apart.
        static string AltTabIneligibleIgnoreChain(IntPtr hwnd)
        {
            if (!NativeMethods.IsWindowVisible(hwnd)) return "invisible";

            TrackedWindow tw = TrackWindowEntry(hwnd);
            string cn = tw != null && tw.ClassName != null ? tw.ClassName : ClassNameOfRaw(hwnd);
            if (tw != null && tw.ClassName == null) tw.ClassName = cn;
            // frameless UWP system hosts (text input, search, shell dialogs)
            // never belong in the cycle; real UWP apps live behind an
            // ApplicationFrameWindow and stay in.
            if (cn == ClassCoreWindow) return "corewindow";
            // #32769 is the real desktop (GetDesktopWindow): no title, no
            // TOOLWINDOW bit, full-screen size - it must be named outright
            // rather than relying on the empty title it happens to have.
            if (cn == "#32769" || cn == "Progman" || cn == "WorkerW") return "desktop";

            long nowMs = HookClock.ElapsedMilliseconds;
            bool cacheFresh = _windowEventsInstalled && tw != null && tw.Epoch == _windowStateEpoch
                && (nowMs - tw.VerifiedAtMs) < 5000;

            if (!(cacheFresh && tw.CloakValid && tw.Cloak == 0))
            {
                int cloak = WindowCloak(hwnd);
                if (tw != null)
                {
                    tw.Cloak = cloak;
                    tw.CloakValid = true;
                    tw.Epoch = _windowStateEpoch;
                    tw.VerifiedAtMs = nowMs;
                }
                if (cloak != 0)
                {
                    if (cloak != 2 /* DWM_CLOAKED_SHELL */ && cn != ClassAppFrame) return "cloaked";
                    if (!WasRecentlyForeground(hwnd) || !OnCurrentDesktop(hwnd, false)) return "cloaked";
                }
            }

            // Fully transparent (opacity 0) - see IsAlphaInvisible. Same
            // user-visible effect as cloaked/invisible: nothing to show, no
            // entry to offer.
            if (IsAlphaInvisible(hwnd)) return "alpha-0";

            int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0 && (ex & NativeMethods.WS_EX_APPWINDOW) == 0) return "toolwindow";

            NativeMethods.RECT titleRect;
            bool hasRealSize = NativeMethods.GetWindowRect(hwnd, out titleRect)
                && titleRect.Right - titleRect.Left > 1
                && titleRect.Bottom - titleRect.Top > 1;
            if (!hasRealSize) return "tiny";   // hairline helpers: tooltips, tray icons, input strips

            string title;
            if (_windowEventsInstalled && tw != null && tw.Title != null && !tw.TitleDirty)
                title = tw.Title;
            else
            {
                title = GetWindowTitle(hwnd);
                if (tw != null) { tw.Title = title; tw.TitleDirty = false; }
            }
            if (title == "Windows Input Experience") return "input-experience";

            bool onCurrentDesktop;
            if (cacheFresh && tw.DesktopValid)
                onCurrentDesktop = tw.OnCurrentDesktop;
            else
            {
                onCurrentDesktop = OnCurrentDesktop(hwnd);
                if (tw != null)
                {
                    tw.OnCurrentDesktop = onCurrentDesktop;
                    tw.DesktopValid = true;
                    tw.Epoch = _windowStateEpoch;
                    tw.VerifiedAtMs = nowMs;
                }
            }
            if (!onCurrentDesktop) return "other-desktop";

            if (WindowExe(hwnd) == null) return "no-exe";
            return null;
        }

        static string AltTabIneligibilityReason(IntPtr hwnd)
        {
            return EligibilityMemoized(hwnd, new Dictionary<IntPtr, string>());
        }

        // The canonical eligibility predicate, with a per-enumeration cache of
        // the chain-only check. AltTabIneligibilityReason wraps this uncached.
        //
        // The owner-chain rule calls AltTabIneligibleIgnoreChain on the ROOT as
        // well as on the window itself, and that root is re-evaluated for every
        // popup under it. Each evaluation costs several user32 calls, a DWM
        // attribute read and a COM call to the virtual desktop manager, so a
        // machine with many owned popups paid for the same root repeatedly on
        // every Alt+Tab. Only the chain-only half is cached: the owner rule
        // itself still runs per window, so the RULE cannot change - only the
        // repeated work disappears.
        static string EligibilityMemoized(IntPtr hwnd, Dictionary<IntPtr, string> memo)
        {
            string cached;
            if (memo.TryGetValue(hwnd, out cached)) return cached;
            string why = AltTabIneligibleIgnoreChain(hwnd);
            if (why != null) { memo[hwnd] = why; return why; }

            // Owner chains appear exactly once, represented by their ROOT
            // window. An owned popup sits above its owner and is raised with
            // it, and while a MODAL popup is up the root cannot take focus
            // anyway - a separate popup entry would only trap the user. (A
            // file dialog used to show up next to its own main window exactly
            // like that: the main window carries WS_EX_APPWINDOW, so the dialog
            // fell out of the exe grouping into an entry of its own.)
            //
            // A popup may stand in for the chain only when the root itself is
            // not presentable (hidden, cloaked, alpha-0, toolwindow, other
            // desktop), which keeps "main window hidden while an owned dialog
            // is visible" groups alive. The root probe is served from the same
            // cache, so a root shared by many popups is classified only once.
            IntPtr root = OwnerChainRoot(hwnd);
            string verdict = null;
            if (root != hwnd)
            {
                string rootWhy;
                if (!memo.TryGetValue(root, out rootWhy))
                {
                    rootWhy = AltTabIneligibleIgnoreChain(root);
                    memo[root] = rootWhy;   // a root's full verdict equals its chain verdict
                }
                verdict = rootWhy == null ? "owned-popup" : null;
            }
            memo[hwnd] = verdict;   // cache the full verdict so a repeat query of a popup agrees
            return verdict;
        }

        // Takes a private copy of h, so the caller is free to dispose the
        // result without touching another process's icon.
        //
        // NOTE ON OWNERSHIP: Icon.FromHandle sets ownHandle=false, so this
        // Icon does not destroy the copy on Dispose - the handle lives until
        // the process exits. That looks like a leak and was "fixed" by cloning
        // and destroying the intermediate handle, but Clone() performs a
        // SECOND icon copy, doubling the cost of every icon fetch. Icon
        // loading happens on the Alt+Tab startup path, and the extra cost eats
        // into the window during which this process may hand the foreground
        // on: measured 10 failed switches per 25 gestures, versus 0 with the
        // cheap form. The handle is bounded (one copy per distinct executable,
        // cached for the process lifetime, reclaimed at exit), so paying
        // switching reliability for it is a bad trade. Reverted deliberately.
        static Icon CopyIconSafe(IntPtr h)
        {
            if (h == IntPtr.Zero) return null;
            try
            {
                IntPtr copy = NativeMethods.CopyIcon(h);
                if (copy != IntPtr.Zero) return Icon.FromHandle(copy);
            }
            catch { }
            return null;
        }

        // Returns an icon safe to dispose: it is always a COPY, never an
        // adopted live HICON, because disposing an adopted handle would
        // destroy the target window's own icon, blanking it on screen and in
        // the taskbar.
        static Icon GetAppIcon(IntPtr hwnd, string exe)
        {
            // prefer the window's own icons (exactly what the taskbar shows)
            IntPtr res;
            if (NativeMethods.SendMessageTimeoutW(hwnd, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_SMALL2, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 100, out res) != IntPtr.Zero && res != IntPtr.Zero)
            { Icon i = CopyIconSafe(res); if (i != null) return i; }
            if (NativeMethods.SendMessageTimeoutW(hwnd, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_BIG, IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 100, out res) != IntPtr.Zero && res != IntPtr.Zero)
            { Icon i = CopyIconSafe(res); if (i != null) return i; }
            Icon ci = CopyIconSafe(NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICONSM));
            if (ci != null) return ci;
            ci = CopyIconSafe(NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON));
            if (ci != null) return ci;

            // The shell allocates this handle for us. Adopting it costs
            // nothing extra on the Alt+Tab path (see CopyIconSafe).
            try
            {
                var fi = new NativeMethods.SHFILEINFOW();
                IntPtr r2 = NativeMethods.SHGetFileInfoW(exe, 0x80, ref fi, (uint)Marshal.SizeOf(typeof(NativeMethods.SHFILEINFOW)), NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON | NativeMethods.SHGFI_USEFILEATTRIBUTES);
                if (r2 != IntPtr.Zero && fi.hIcon != IntPtr.Zero) return Icon.FromHandle(fi.hIcon);
            }
            catch { }
            return (Icon)SystemIcons.Application.Clone();
        }

        // Icons are cached per executable for the lifetime of the process.
        // Fetching one costs up to two WM_GETICON round-trips into another
        // process (100 ms timeout each), which is by far the slowest part of
        // opening a cycle - and a rapid Alt+Tab back and forth re-opens one
        // every time. The cache turns every cycle after the first into a
        // dictionary lookup. Entries are owned by the cache, NEVER disposed
        // by a session.
        static Dictionary<string, Icon> _iconCache = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
        const int MaxIconCacheEntries = 512;
        static readonly Queue<string> _iconCacheOrder = new Queue<string>();

        // Bound the per-exe cache (and the HICON copies behind it) for
        // arbitrarily long uptimes. Eviction never touches an icon the
        // current session is displaying; evicted handles are destroyed
        // because every cached icon wraps a copy we own (CopyIconSafe or
        // a Clone), never another process's live handle.
        static void TrimIconCache()
        {
            if (_iconCache.Count < MaxIconCacheEntries) return;
            var inUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _apps) if (entry.Exe != null) inUse.Add(entry.Exe);
            // The previous paint's card snapshot also keeps icons alive: an
            // entry whose exe is no longer in _apps can still be referenced
            // by _chromeCards, and destroying its handle would leave the
            // snapshot pointing at a dead HICON.
            foreach (var slot in _chromeSlots)
            {
                foreach (var card in slot.Cards)
                {
                    if (card.Icon == null) continue;
                    foreach (var kv in _iconCache)
                        if (object.ReferenceEquals(kv.Value, card.Icon)) { inUse.Add(kv.Key); break; }
                }
            }
            int attempts = _iconCacheOrder.Count;
            while (_iconCache.Count >= MaxIconCacheEntries && attempts-- > 0)
            {
                string oldest = _iconCacheOrder.Dequeue();
                Icon icon;
                if (!_iconCache.TryGetValue(oldest, out icon)) continue;
                if (inUse.Contains(oldest)) { _iconCacheOrder.Enqueue(oldest); continue; }
                _iconCache.Remove(oldest);
                EvictIcon(icon);
            }
        }

        static void EvictIcon(Icon icon)
        {
            if (icon == null) return;
            Bitmap cached;
            if (_iconBitmapCache.TryGetValue(icon, out cached))
            {
                _iconBitmapCache.Remove(icon);
                if (cached != null) cached.Dispose();
            }
            RemoveHeaderBitmapsForIcon(icon);
            try { if (icon.Handle != IntPtr.Zero) NativeMethods.DestroyIcon(icon.Handle); }
            catch { }
        }
        // UI-thread-only cache of pre-scaled 96-DPI premultiplied bitmaps per Icon.
        // Avoids paying GDI/HICON conversion in Graphics.DrawIcon on every frame.
        static readonly Dictionary<Icon, Bitmap> _iconBitmapCache = new Dictionary<Icon, Bitmap>();
        static int _iconBitmapSize;
        static Func<IntPtr, string, Icon> _iconLoader = GetAppIcon;
        struct IconRequest { public string Exe; public IntPtr Hwnd; }
        static readonly Queue<IconRequest> _iconQueue = new Queue<IconRequest>();
        static readonly HashSet<string> _iconsPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly AutoResetEvent _iconWake = new AutoResetEvent(false);
        static Thread _iconWorker;
        static int _iconQueuedCount;
        static System.Windows.Forms.Timer _iconRefreshTimer;

        static void ClearIconBitmapCache()
        {
            foreach (var kv in _iconBitmapCache)
                if (kv.Value != null) kv.Value.Dispose();
            _iconBitmapCache.Clear();
        }

        static Bitmap GetIconBitmap(Icon icon, int size)
        {
            if (icon == null || size <= 0) return null;
            if (size != _iconBitmapSize)
            {
                ClearIconBitmapCache();
                _iconBitmapSize = size;
            }
            Bitmap cached;
            if (_iconBitmapCache.TryGetValue(icon, out cached)) return cached;
            if (_iconBitmapCache.Count >= 256) ClearIconBitmapCache();
            Bitmap bmp = null;
            try
            {
                bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
                bmp.SetResolution(96f, 96f);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawIcon(icon, new Rectangle(0, 0, size, size));
                }
                _iconBitmapCache[icon] = bmp;
                return bmp;
            }
            catch
            {
                if (bmp != null) bmp.Dispose();
                return null;
            }
        }

        static void QueueIcon(string exe, IntPtr hwnd)
        {
            if (!_iconsPending.Add(exe)) return;
            if (_iconWorker == null)
            {
                _iconWorker = new Thread(IconWorkerLoop);
                _iconWorker.IsBackground = true;
                _iconWorker.SetApartmentState(ApartmentState.STA);
                _iconWorker.Start();
            }
            lock (_iconQueue) _iconQueue.Enqueue(new IconRequest { Exe = exe, Hwnd = hwnd });
            _iconQueuedCount++;
            _iconWake.Set();
        }

        static void IconWorkerLoop()
        {
            while (true)
            {
                IconRequest request;
                lock (_iconQueue)
                {
                    if (_iconQueue.Count == 0) { request = new IconRequest(); }
                    else request = _iconQueue.Dequeue();
                }
                if (request.Exe == null) { _iconWake.WaitOne(); continue; }
                Icon loaded = null;
                try { loaded = _iconLoader(request.Hwnd, request.Exe); }
                catch { }
                if (loaded == null) loaded = (Icon)SystemIcons.Application.Clone();
                Icon completed = loaded;
                try
                {
                    if (_msg == null || _msg.IsDisposed || !_msg.IsHandleCreated) { completed.Dispose(); continue; }
                    _msg.BeginInvoke((Action)delegate
                    {
                        _iconsPending.Remove(request.Exe);
                        Icon replaced;
                        bool isNew = !_iconCache.TryGetValue(request.Exe, out replaced);
                        if (!isNew && !object.ReferenceEquals(replaced, completed))
                        {
                            // Reloaded icon: the session entry is switched
                            // to the new icon below before anything paints.
                            Bitmap stale;
                            if (_iconBitmapCache.TryGetValue(replaced, out stale))
                            {
                                _iconBitmapCache.Remove(replaced);
                                if (stale != null) stale.Dispose();
                            }
                            // The previous paint's card snapshot may still
                            // reference the icon whose handle is about to be
                            // destroyed. Clearing the snapshot makes the next
                            // paint rebuild the card instead of reusing pixels
                            // belonging to a destroyed handle.
                            foreach (var slot in _chromeSlots)
                            {
                                for (int cardIndex = 0; cardIndex < slot.Cards.Count; cardIndex++)
                                {
                                    if (object.ReferenceEquals(slot.Cards[cardIndex].Icon, replaced))
                                    {
                                        var card = slot.Cards[cardIndex];
                                        card.Icon = null;
                                        slot.Cards[cardIndex] = card;
                                    }
                                }
                                slot.PageValid = false;
                            }
                            RemoveHeaderBitmapsForIcon(replaced);
                            try { if (replaced.Handle != IntPtr.Zero) NativeMethods.DestroyIcon(replaced.Handle); } catch { }
                        }
                        _iconCache[request.Exe] = completed;
                        if (isNew) { _iconCacheOrder.Enqueue(request.Exe); TrimIconCache(); }
                        if (_iconBitmapSize > 0) GetIconBitmap(completed, _iconBitmapSize);
                        bool changed = false;
                        foreach (var entry in _apps)
                        {
                            if (string.Equals(entry.Exe, request.Exe, StringComparison.OrdinalIgnoreCase))
                            { entry.Icon = completed; changed = true; }
                        }
                        if (changed && _session && !_committing)
                        {
                            if (_iconRefreshTimer == null)
                            {
                                _iconRefreshTimer = new System.Windows.Forms.Timer { Interval = 50 };
                                _iconRefreshTimer.Tick += delegate
                                {
                                    _iconRefreshTimer.Stop();
                                    if (_session && !_committing && _overlayRevealed) RenderChrome(true, true);
                                };
                            }
                            _iconRefreshTimer.Stop();
                            _iconRefreshTimer.Start();
                        }
                    });
                }
                catch (InvalidOperationException) { completed.Dispose(); }
            }
        }

        static Icon CachedIcon(string exe, IntPtr hwnd)
        {
            if (string.IsNullOrEmpty(exe)) exe = "?";
            Icon ic;
            if (_iconCache.TryGetValue(exe, out ic) && ic != null) return ic;
            QueueIcon(exe, hwnd);
            return SystemIcons.Application;
        }

        // ================= state machine =================
        // Every WM_APP_* handler runs inside the message pump: an exception
        // escaping here unwinds out of WndProc and tears down the process.
        // Nothing in this switch may throw through - worst case we end the
        // session and let the native switcher have the gesture back.
        static void HandleAppMsg(int msg, IntPtr wparam)
        {
            try
            {
                DispatchAppMsg(msg, wparam);
            }
            catch (Exception e)
            {
                Log("  app message failed: " + e.GetType().Name + ": " + e.Message);
                try
                {
                    if (_session) EndSession();
                }
                catch { }
            }
        }

        static void DispatchAppMsg(int msg, IntPtr wparam)
        {
            switch (msg)
            {
                case NativeMethods.WM_APP_START:
                    bool reverse = wparam != IntPtr.Zero;
                    if (_committing) { ReplayNativeTab(reverse); break; }
                    if (_session) MoveIndex(reverse ? -1 : 1);
                    else
                    {
                        Log("hotkey: alt+tab -> start");
                        StartSession(reverse);
                        if (!_session) { ReplayNativeTab(reverse); break; }
                    }
                    if (_session && !AltDown()) Commit();
                    break;
                case NativeMethods.WM_APP_NEXT: if (_session) MoveIndex(1); break;
                case NativeMethods.WM_APP_PREV: if (_session) MoveIndex(-1); break;
                case NativeMethods.WM_APP_COMMIT: if (_session) { Log("hotkey: alt up -> commit"); Commit(); } break;
                case NativeMethods.WM_APP_CANCEL: if (_session) Cancel(); break;
                case NativeMethods.WM_APP_EXIT: PerformExit(); break;
                case NativeMethods.WM_APP_UNREGISTER_THUMBS: DrainPendingUnregisterThumbs(); break;
                case NativeMethods.WM_APP_MOVE_ROW:
                    if (_session && _apps.Count > 0)
                    {
                        int cols = Math.Max(1, _layout.cols);
                        MoveIndex(wparam.ToInt32() < 0 ? -cols : cols);
                    }
                    break;
                case NativeMethods.WM_APP_COMMITAT:
                    if (!_session) break;
                    // The index arrives from a posted message, so treat it as
                    // untrusted input rather than assuming it is in range.
                    int wanted = (int)wparam;
                    string clickedKey = _pendingCommitKey;
                    _pendingCommitKey = null;
                    if (clickedKey != null)
                    {
                        // The clicked card may have been refreshed away
                        // between the down and this message. Cancelling is
                        // the only safe outcome: falling back to the raw
                        // slot index could commit to a different window now
                        // occupying that slot.
                        bool found = false;
                        for (int i = 0; i < _apps.Count; i++)
                            if (_apps[i].Key == clickedKey) { wanted = i; found = true; break; }
                        if (!found)
                        {
                            Log("  commit-at cancelled: clicked card no longer present");
                            break;
                        }
                    }
                    if (wanted < 0 || wanted >= _apps.Count) { Log("  commit-at index out of range: " + wanted); break; }
                    Log("  commit-at slot=" + wanted + " key=" + LogText(clickedKey));
                    _index = wanted;
                    int commitPage = Logic.PageStartFor(_index, _apps.Count, _layout.pageSize);
                    if (commitPage != _pageStart)
                    {
                        _pageStart = commitPage;
                        RegisterThumbnails();
                        RenderChrome(true, true);
                    }
                    else RenderChrome(false, true);
                    Commit();
                    break;
            }
        }

        static double MonitorScale(IntPtr hwnd, out NativeMethods.RECT work)
        {
            IntPtr m = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO));
            if (m != IntPtr.Zero && NativeMethods.GetMonitorInfoW(m, ref mi)) work = mi.rcWork;
            else work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
            uint dx, dy;
            if (m != IntPtr.Zero && NativeMethods.GetDpiForMonitor(m, NativeMethods.MDT_EFFECTIVE_DPI, out dx, out dy) == 0 && dx != 0)
                return dx / 96.0;
            return 1.0;
        }

        // ================= activation history =================
        struct ForegroundWindow
        {
            public IntPtr Hwnd;
            public uint Thread;
            public uint Pid;
            public string AppId;
            public uint Tick;
            public bool FromPoll;
        }

        static readonly List<ForegroundWindow> _mru = new List<ForegroundWindow>();
        static ForegroundWindow _observedForeground;
        static uint _ignoreForegroundThrough;
        static bool _hasForegroundWatermark;
        static IntPtr _foregroundHook;
        static IntPtr _lastReconciledRawForeground;
        static IntPtr _lastReconciledRepForeground;
        static NativeMethods.WinEventProc _foregroundCallback;
        const int MruLimit = 24;
        const uint ShortRoundTripMs = 400;
        const uint RecentlyForegroundMs = 5000;
        const uint ForegroundWatermarkWindowMs = 30000;

        static uint CurrentTick() { return unchecked((uint)Environment.TickCount); }

        static string AppIdOfProcess(uint pid)
        {
            if (pid == 0) return null;
            IntPtr process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                var appId = new StringBuilder(130);
                uint length = (uint)appId.Capacity;
                int result = NativeMethods.GetApplicationUserModelId(process, ref length, appId);
                if (result == 122 && length > appId.Capacity && length <= 1024)
                {
                    appId.Capacity = (int)length;
                    result = NativeMethods.GetApplicationUserModelId(process, ref length, appId);
                }
                return result == 0 && appId.Length != 0 ? appId.ToString() : null;
            }
            finally { NativeMethods.CloseHandle(process); }
        }

        static string UwpAppId(IntPtr frame)
        {
            if (frame == IntPtr.Zero || ClassNameOf(frame) != ClassAppFrame) return null;
            IntPtr core = UwpCoreWindowOf(frame);
            if (core != IntPtr.Zero)
            {
                uint pid;
                NativeMethods.GetWindowThreadProcessId(core, out pid);
                string id = AppIdOfProcess(pid);
                if (id != null) return id;
            }
            uint hostPid;
            NativeMethods.GetWindowThreadProcessId(frame, out hostPid);
            string found = null;
            NativeMethods.EnumChildWindows(frame, delegate(IntPtr child, IntPtr lp)
            {
                uint cpid;
                NativeMethods.GetWindowThreadProcessId(child, out cpid);
                if (cpid == 0 || cpid == hostPid) return true;
                string id = AppIdOfProcess(cpid);
                if (id != null) { found = id; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static ForegroundWindow CaptureForeground(IntPtr hwnd, uint tick)
        {
            uint pid;
            uint thread = NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (thread == 0) return new ForegroundWindow();
            string appId = UwpAppId(hwnd);
            if (appId == null && ClassNameOf(hwnd) == ClassCoreWindow) appId = AppIdOfProcess(pid);
            return new ForegroundWindow { Hwnd = hwnd, Thread = thread, Pid = pid, AppId = appId, Tick = tick };
        }

        static bool SameForegroundWindow(ForegroundWindow first, ForegroundWindow second)
        {
            return first.Hwnd == second.Hwnd && first.Thread == second.Thread && first.Pid == second.Pid;
        }

        static bool IsOriginalWindow(ForegroundWindow window)
        {
            uint pid;
            uint thread = NativeMethods.GetWindowThreadProcessId(window.Hwnd, out pid);
            return thread != 0 && thread == window.Thread && pid == window.Pid;
        }

        static void PushMru(ForegroundWindow window, uint tick)
        {
            if (window.Hwnd == IntPtr.Zero) return;
            _mru.RemoveAll(entry => entry.Hwnd == window.Hwnd);
            window.Tick = tick;
            _mru.Insert(0, window);
            if (_mru.Count > MruLimit) _mru.RemoveRange(MruLimit, _mru.Count - MruLimit);
        }

        static void ObserveForeground(ForegroundWindow entered)
        {
            if (entered.Hwnd == IntPtr.Zero) return;
            if (SameForegroundWindow(entered, _observedForeground))
            {
                if (!entered.FromPoll) _observedForeground.FromPoll = false;
                return;
            }
            // Ignore brief shell/tool-window interruptions. Eligible windows
            // still count when the user quickly switches away and back.
            bool shortRoundTrip = _mru.Count > 0 && SameForegroundWindow(entered, _mru[0])
                && unchecked(entered.Tick - _observedForeground.Tick) < ShortRoundTripMs
                && AltTabIneligibilityReason(_observedForeground.Hwnd) != null;
            if (!shortRoundTrip) PushMru(_observedForeground, entered.Tick);
            _observedForeground = entered;
        }

        static bool SyncForegroundMru(IntPtr foreground)
        {
            uint tick = CurrentTick();
            if (foreground != IntPtr.Zero && AltTabIneligibilityReason(foreground) != null)
            {
                if (_observedForeground.Hwnd != IntPtr.Zero && AltTabIneligibilityReason(_observedForeground.Hwnd) == null)
                    PushMru(_observedForeground, tick);
                return true;
            }
            var current = CaptureForeground(foreground, tick);
            bool wasObserved = current.Hwnd != IntPtr.Zero
                && SameForegroundWindow(current, _observedForeground) && !_observedForeground.FromPoll;
            current.FromPoll = !wasObserved;
            ObserveForeground(current);
            PushMru(_observedForeground, tick);
            return wasObserved;
        }

        static void RememberActivation(IntPtr source, IntPtr target)
        {
            uint tick = CurrentTick();
            IntPtr targetNorm = NormalizeForeground(target);
            if (targetNorm == IntPtr.Zero) targetNorm = RepresentativeOf(target);
            var entered = CaptureForeground(targetNorm, tick);
            if (entered.Hwnd == IntPtr.Zero) return;
            IntPtr sourceNorm = NormalizeForeground(source);
            if (sourceNorm == IntPtr.Zero) sourceNorm = RepresentativeOf(source);
            var left = CaptureForeground(sourceNorm, tick);
            if (left.Hwnd == IntPtr.Zero && _mru.Count > 0 && _mru[0].Hwnd == source) left = _mru[0];
            if (left.Hwnd != IntPtr.Zero && AltTabIneligibilityReason(left.Hwnd) == null)
                PushMru(left, tick);
            PushMru(entered, tick);
            _observedForeground = entered;
            _lastReconciledRawForeground = IntPtr.Zero;
            _lastReconciledRepForeground = IntPtr.Zero;
        }

        static void HandleForegroundEvent(IntPtr hwnd, uint eventTime, bool ignoreOwn)
        {
            HandleForegroundEvent(hwnd, eventTime, CurrentTick(), ignoreOwn);
        }

        static void HandleForegroundEvent(IntPtr hwnd, uint eventTime, uint now, bool ignoreOwn)
        {
            // OUTOFCONTEXT callbacks arrive on our UI thread. Use a bounded
            // post-handoff watermark to reject stale queued events without risking
            // signed 32-bit TickCount wraparound after 24.85 days of uptime.
            // The open overlay has its own frozen order. External focus can
            // still change and should count towards the following gesture.
            if (hwnd == IntPtr.Zero || _committing) return;
            if (_hasForegroundWatermark)
            {
                if (unchecked(now - _ignoreForegroundThrough) >= ForegroundWatermarkWindowMs)
                    _hasForegroundWatermark = false;
                else if (unchecked((int)(eventTime - _ignoreForegroundThrough)) <= 0)
                    return;
                else
                    _hasForegroundWatermark = false;
            }
            try
            {
                if (ignoreOwn && IsOwnWindow(hwnd)) return;
                IntPtr representative = NormalizeForeground(hwnd);
                if (representative == IntPtr.Zero) return;
                if (AltTabIneligibilityReason(representative) != null) return;
                _lastReconciledRawForeground = IntPtr.Zero;
                _lastReconciledRepForeground = IntPtr.Zero;
                ObserveForeground(CaptureForeground(representative, eventTime));
            }
            catch (Exception) { }  // never unwind the native callback
        }

        static void OnForegroundEvent(IntPtr hook, uint type, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime)
        {
            if (objectId != 0 || childId != 0) return;
            HandleForegroundEvent(hwnd, eventTime, true);
        }

        static void ReconcileForeground(bool force = false)
        {
            if (_exitRequested || _session || _committing) return;
            IntPtr raw = NativeMethods.GetForegroundWindow();
            if (raw == IntPtr.Zero || IsOwnWindow(raw)) return;
            if (!force && raw == _lastReconciledRawForeground
                && _lastReconciledRepForeground != IntPtr.Zero
                && _observedForeground.Hwnd == _lastReconciledRepForeground
                && !_observedForeground.FromPoll)
                return;
            IntPtr representative = NormalizeForeground(raw);
            if (representative == IntPtr.Zero) return;
            if (AltTabIneligibilityReason(representative) != null) return;
            _lastReconciledRawForeground = raw;
            _lastReconciledRepForeground = representative;
            var current = CaptureForeground(representative, CurrentTick());
            if (current.Hwnd == IntPtr.Zero) return;
            if (SameForegroundWindow(current, _observedForeground))
            {
                _observedForeground.FromPoll = false;
                return;
            }
            ObserveForeground(current);
        }

        static void InstallForegroundHook()
        {
            _ignoreForegroundThrough = CurrentTick();
            _hasForegroundWatermark = true;
            _foregroundCallback = OnForegroundEvent;
            _foregroundHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _foregroundCallback, 0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            int error = _foregroundHook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            HealthLog("foreground hook installed=" + (_foregroundHook != IntPtr.Zero) + " error=" + error);
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (foreground != IntPtr.Zero && !IsOwnWindow(foreground))
                SyncForegroundMru(NormalizeForeground(foreground));
        }

        static void FinishForegroundHandoff(bool armWatermark = true)
        {
            if (armWatermark)
            {
                _ignoreForegroundThrough = CurrentTick();
                _hasForegroundWatermark = true;
            }
            _committing = false;
            if (!armWatermark) ReconcileForeground(true);
        }

        static bool WasRecentlyForeground(IntPtr hwnd)
        {
            return WasRecentlyForeground(hwnd, CurrentTick(), UwpAppId);
        }

        static bool WasRecentlyForeground(IntPtr hwnd, uint now, Func<IntPtr, string> appIdOf)
        {
            if (_observedForeground.Hwnd == hwnd && IsOriginalWindow(_observedForeground)) return true;
            string appId = null;
            bool checkedAppId = false;
            if (_observedForeground.AppId != null && !IsOriginalWindow(_observedForeground)
                && unchecked(now - _observedForeground.Tick) < RecentlyForegroundMs)
            {
                appId = appIdOf(hwnd);
                checkedAppId = true;
                if (String.Equals(_observedForeground.AppId, appId, StringComparison.OrdinalIgnoreCase)) return true;
            }
            foreach (var entry in _mru)
            {
                if (unchecked(now - entry.Tick) >= RecentlyForegroundMs) break;
                if (entry.Hwnd == hwnd && IsOriginalWindow(entry)) return true;
                if (entry.AppId == null || IsOriginalWindow(entry)) continue;
                if (!checkedAppId) { appId = appIdOf(hwnd); checkedAppId = true; }
                if (String.Equals(entry.AppId, appId, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static void RankForegroundHistory(List<AppEntry> order)
        {
            RankForegroundHistory(order, UwpAppId);
        }

        static void RankForegroundHistory(List<AppEntry> order, Func<IntPtr, string> appIdOf)
        {
            if (_mru.Count == 0 || order.Count == 0) return;
            Dictionary<IntPtr, string> appIds = null;
            for (int i = 0; i < _mru.Count; i++)
            {
                var previous = _mru[i];
                if (IsOriginalWindow(previous))
                {
                    var exact = order.Find(entry => entry.ReprHwnd == previous.Hwnd);
                    if (exact == null)
                    {
                        IntPtr normalized = NormalizeForeground(previous.Hwnd);
                        if (normalized != IntPtr.Zero && normalized != previous.Hwnd)
                            exact = order.Find(entry => entry.ReprHwnd == normalized);
                    }
                    if (exact != null && exact.Mru < 0) exact.Mru = i;
                    continue;
                }
                if (previous.AppId == null) continue;
                // An app ID can recover a recycled frame, but cannot identify
                // a particular view when several windows share that app ID.
                if (appIds == null) appIds = new Dictionary<IntPtr, string>();
                AppEntry replacement = null;
                foreach (var entry in order)
                {
                    string candidateId;
                    if (!appIds.TryGetValue(entry.ReprHwnd, out candidateId))
                    {
                        candidateId = appIdOf(entry.ReprHwnd);
                        appIds[entry.ReprHwnd] = candidateId;
                    }
                    if (!String.Equals(previous.AppId, candidateId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (replacement != null) { replacement = null; break; }
                    replacement = entry;
                }
                if (replacement != null && replacement.Mru < 0) replacement.Mru = i;
            }
        }

        static bool IsShellDesktopOrTaskbar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            string cn = ClassNameOf(hwnd);
            return cn == "Shell_TrayWnd" || cn == "Shell_SecondaryTrayWnd"
                || cn == "Progman" || cn == "WorkerW" || cn == "#32769"
                || cn == "NotifyIconOverflowWindow"
                || cn == "TopLevelWindowForOverflowXamlIsland"
                || cn == "TaskListThumbnailWnd";
        }

        // One entry per eligible top-level window, in raw Z-order. The current
        // application contributes only its normalized foreground representative;
        // all its sibling windows (including owned WS_EX_APPWINDOW entries) are
        // excluded. Other applications contribute every eligible window.
        // StartSession and in-session refresh pass the same frozen context, so
        // a refresh produces the same entries and can diff them by window key.
        static List<AppEntry> EnumerateEntries(IntPtr currentHwnd, string currentExe)
        {
            // The per-hwnd exe cache is process-wide, so it must be reset per
            // enumeration or a window that has since been recreated keeps the
            // previous mapping.
            _exeMemo.Clear();
            _exeMemoActive = true;
            try
            {
                // StartSession already resolved the foreground window's exe for
                // the pin. Seeding it keeps the most expensive call in the hot
                // path (OpenProcess + QueryFullProcessImageName) from running a
                // second time on the same handle in the same gesture.
                if (currentHwnd != IntPtr.Zero && currentExe != null) _exeMemo[currentHwnd] = currentExe;
                bool filterCurrentExe = currentHwnd != IntPtr.Zero && !IsShellDesktopOrTaskbar(currentHwnd);
                var order = new List<AppEntry>();
                var byKey = new Dictionary<string, AppEntry>(StringComparer.Ordinal);
                // Memoized per enumeration. The owner-chain rule evaluates a
                // window's root as well, so without this the common case (many
                // visible popups under one root) re-runs the full predicate on the
                // same root for every one of them - roughly doubling the user32,
                // DWM and COM calls per Alt+Tab. Scoped to this call so a window
                // that changes state between refreshes is re-evaluated.
                var ignoreMemo = new Dictionary<IntPtr, string>();
                int rank = 0;
                NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
                {
                  try
                  {
                    // Any window we inspect can be hostile: the title/class reads
                    // marshal into another process, DWM can fail, and the virtual
                    // desktop manager is COM. An exception thrown from inside an
                    // EnumWindows callback escapes across the unmanaged frame and
                    // kills the process, so every failure is contained here and the
                    // window is simply skipped.
                    // Every top-level window consumes one Z-order slot, including
                    // filtered siblings. Incrementing only on the skip branches
                    // gives adjacent windows the same rank and makes their sort
                    // order unstable between gestures.
                    int myRank = rank++;
                    // Single predicate serves filter AND log: no double evaluation,
                    // no second copy to drift out of sync. Memoized because the
                    // owner-chain rule evaluates the root as well.
                    string why = EligibilityMemoized(hwnd, ignoreMemo);
                    if (why != null)
                    {
                        // Verbose only: this fires for EVERY top-level window on the
                        // machine (~900 here) on EVERY Alt+Tab, and each Log is a
                        // Flush() to disk on the startup path - which pushed the
                        // first paint past 300ms and exhausted the 8MB log cap
                        // within minutes. Without --log-verbose these lines carry
                        // no information anyway (titles are redacted).
                        if (_logVerbose)
                            Log("  skip 0x" + hwnd.ToInt64().ToString("X") + " [" + ClassNameOf(hwnd)
                                + "] \"" + LogText(GetWindowTitle(hwnd)) + "\" - " + why);
                        return true;
                    }
                    // The predicate already vetted that an exe resolves; re-resolve
                    // here to obtain the value itself.
                    string exe = WindowExe(hwnd);
                    // Do not manufacture an entry for an ineligible current window,
                    // and do not let a sibling take its place. Applying this before
                    // the owned-popup branch gives both kinds of entry one rule.
                    if (filterCurrentExe
                        && string.Equals(exe, currentExe, StringComparison.OrdinalIgnoreCase)
                        && hwnd != currentHwnd) return true;
                    int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                    // WS_EX_APPWINDOW alone does not change per-window grouping:
                    // Electron main windows commonly set it. The flag remains useful
                    // for diagnostics and for windows representing a hidden owner.
                    bool ownEntry = (ex & NativeMethods.WS_EX_APPWINDOW) != 0
                        && NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero;
                    string key = exe + "|" + hwnd.ToInt64().ToString("X");
                    AppEntry e;
                    if (!byKey.TryGetValue(key, out e))
                    {
                        e = new AppEntry
                        {
                            Exe = exe,
                            Key = key,
                            ReprHwnd = hwnd,
                            Rank = myRank,
                            OwnEntry = ownEntry,
                            // topmost windows sit at the head of the raw Z-order but
                            // usually haven't been activated recently (PowerToys
                            // CropAndLock crops, always-on-top tools, ...); sorting
                            // them raw would let one stale overlay hog the top of
                            // every Alt+Tab cycle, so they are demoted below
                            Topmost = (ex & NativeMethods.WS_EX_TOPMOST) != 0
                        };
                        TrackedWindow twTitle = null;
                        if (_windowEventsInstalled && _windowTable.TryGetValue(hwnd, out twTitle)
                            && twTitle.Title != null && !twTitle.TitleDirty)
                        {
                            e.Title = twTitle.Title;
                        }
                        else
                        {
                            e.Title = GetWindowTitle(hwnd);
                            if (twTitle != null) { twTitle.Title = e.Title; twTitle.TitleDirty = false; }
                        }
                        byKey[key] = e;
                        order.Add(e);
                        if (ownEntry && _log != null)
                            Log("  own entry (WS_EX_APPWINDOW) 0x" + hwnd.ToInt64().ToString("X")
                                + " \"" + LogText(e.Title) + "\"");
                    }
                    return true;
                  }
                  catch { return true; }   // skip this window; never throw across the callback boundary
                }, IntPtr.Zero);
                RankForegroundHistory(order);
                PruneWindowTable();
                return order;
            }
            finally
            {
                _exeMemoActive = false;
                _exeMemo.Clear();
            }
        }

        static void StartSession(bool reverse)
        {
            long tStart = Stopwatch.GetTimestamp();
            double usPerTick = 1000000.0 / Stopwatch.Frequency;
            uint perfQueue = unchecked(CurrentTick() - _hookEventTime);
            IntPtr fgRaw = NativeMethods.GetForegroundWindow();
            if (fgRaw == IntPtr.Zero) { Log("start aborted: no foreground window"); return; }
            string fgExe = WindowExeCore(fgRaw);
            if (fgExe == null)
            {
                Log("start aborted: no exe for fg 0x" + fgRaw.ToInt64().ToString("X")
                    + " [" + ClassNameOf(fgRaw) + "] \"" + LogText(GetWindowTitle(fgRaw)) + "\"");
                return;
            }
            IntPtr fg = RepresentativeOf(fgRaw);
            if (fg == IntPtr.Zero || !NativeMethods.IsWindowVisible(fg)) fg = fgRaw;
            IntPtr fgEntry = EntryHandleForForeground(fg);
            if (fgEntry != fg)
            {
                Log("fg entry 0x" + fg.ToInt64().ToString("X") + " -> 0x" + fgEntry.ToInt64().ToString("X")
                    + " (foreground is not a card; pinning its root)");
                fg = fgEntry;
                fgExe = WindowExeCore(fg);
                if (fgExe == null)
                {
                    Log("start aborted: no exe for entry 0x" + fg.ToInt64().ToString("X"));
                    return;
                }
            }
            bool foregroundWasObserved = SyncForegroundMru(fg);
            _pendingCommitKey = null;
            CancelDeferredActivation();
            NativeMethods.RECT work;
            double scale = MonitorScale(fg, out work);
            if (_log != null)
                Log("fg 0x" + fgRaw.ToInt64().ToString("X") + " [" + ClassNameOf(fgRaw) + "] \""
                    + LogText(GetWindowTitle(fgRaw)) + "\" -> repr 0x" + fg.ToInt64().ToString("X")
                    + " exe=" + LogText(Path.GetFileName(fgExe)));

            var order = EnumerateEntries(fg, fgExe);
            long tEnum = Stopwatch.GetTimestamp();
            if (order.Count == 0)
            {
                Log("start aborted: no apps in cycle ("
                    + ((tEnum - tStart) * usPerTick / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "ms)");
                EndSession();
                return;
            }

            _scale = scale;
            _work = work;
            Logic.ComputeLayout(work, order.Count, _scale, ref _layout);
            _scale = _layout.scale;

            _apps = order;
            bool fgPinned = SortSessionEntries(fg, order, foregroundWasObserved);
            _index = Logic.InitialIndex(order.Count, reverse, fgPinned);
            _pageStart = Logic.PageStartFor(_index, _apps.Count, _layout.pageSize);
            if (_log != null)
            {
                Log("fgPinned=" + fgPinned + " index=" + _index);
                var sb2 = new StringBuilder("order:");
                foreach (var e in _apps)
                    sb2.Append(' ').Append(LogText(System.IO.Path.GetFileNameWithoutExtension(e.Exe)))
                       .Append('@').Append(e.Rank).Append(e.Topmost ? "*" : "")
                       .Append(e.Mru >= 0 ? "#" + e.Mru : "");
                Log(sb2.ToString());
            }
            long tSort = Stopwatch.GetTimestamp();

            _moveCount = 0; _moveTotalTicks = 0; _moveMaxTicks = 0;
            _overlayRevealed = false;
            _sessionForeground = fg;
            _sessionForegroundExe = fgExe;
            SetSessionActive(true);
            UpdateHookHealthTimerInterval();
            if (_hookGestureGeneration != _hookGeneration)
            {
                _hookGestureGeneration = _hookGeneration;
                HealthLog("switcher session started generation=" + _hookGeneration);
            }

            if (_popupDelayMs <= 0)
            {
                ShowSessionOverlay(tStart, tEnum, tSort, perfQueue, foregroundWasObserved);
                return;
            }
            if (_revealDelayTimer != null)
            {
                if (AltDown())
                {
                    _revealDelayTimer.Interval = _popupDelayMs;
                    _revealDelayTimer.Start();
                }
                else
                {
                    _revealDelayTimer.Stop();
                }
            }
            long tReady = Stopwatch.GetTimestamp();
            HealthLog("perf start fastPath=True enumUs=" + ((long)((tEnum - tStart) * usPerTick))
                + " sortUs=" + ((long)((tSort - tEnum) * usPerTick))
                + " readyUs=" + ((long)((tReady - tStart) * usPerTick))
                + " apps=" + _apps.Count + " queue=" + perfQueue
                + " foregroundObserved=" + foregroundWasObserved);
        }

        static void ShowSessionOverlay(long tStart = 0, long tEnum = 0, long tSort = 0, uint perfQueue = 0, bool foregroundWasObserved = false)
        {
            if (!_session || _overlayRevealed) return;
            if (_revealDelayTimer != null) _revealDelayTimer.Stop();
            long tBegin = tStart != 0 ? tStart : Stopwatch.GetTimestamp();
            double usPerTick = 1000000.0 / Stopwatch.Frequency;
            long tOverlay0 = Stopwatch.GetTimestamp();
            int perfIconCacheBefore = _iconQueuedCount;
            foreach (var e in _apps) e.Icon = CachedIcon(e.Exe, e.ReprHwnd);
            long tIcons = Stopwatch.GetTimestamp();
            _sessionLight = LightTheme();
            _sessionAccent = AccentColor();
            PreparePanel();
            long tPanel = Stopwatch.GetTimestamp();
            RegisterThumbnails();
            long tThumbs = Stopwatch.GetTimestamp();
            bool reuseChrome = ChromePageMatches();
            RenderChrome(!reuseChrome, false);
            long tChrome = Stopwatch.GetTimestamp();
            RevealOverlay();
            long tReveal = Stopwatch.GetTimestamp();
            InstallMouseHook();
            if (_refreshTimer != null) _refreshTimer.Start();
            _overlayRevealed = true;

            long iconsUs = (long)((tIcons - tOverlay0) * usPerTick);
            long panelUs = (long)(((tPanel - tIcons) + (tReveal - tChrome)) * usPerTick);
            long thumbsUs = (long)((tThumbs - tPanel) * usPerTick);
            long chromeUs = (long)((tChrome - tThumbs) * usPerTick);
            long revealUs = (long)((tReveal - tChrome) * usPerTick);
            long totalUs = (long)((tReveal - tBegin) * usPerTick);

            if (tStart != 0)
            {
                HealthLog("perf start fastPath=False enum=" + ((long)((tEnum - tStart) * usPerTick / 1000.0))
                    + " enumUs=" + ((long)((tEnum - tStart) * usPerTick))
                    + " sortUs=" + ((long)((tSort - tEnum) * usPerTick))
                    + " iconsUs=" + iconsUs + " panelUs=" + panelUs + " thumbsUs=" + thumbsUs
                    + " chromeUs=" + chromeUs + " revealUs=" + revealUs
                    + " total=" + ((long)(totalUs / 1000.0)) + " totalUs=" + totalUs
                    + " newIcons=" + (_iconQueuedCount - perfIconCacheBefore) + " apps=" + _apps.Count
                    + " queue=" + perfQueue + " ready=" + ((long)(totalUs / 1000.0))
                    + " chromeReuse=" + reuseChrome + " foregroundObserved=" + foregroundWasObserved + ChromeStageSummary());
            }
            else
            {
                HealthLog("perf reveal iconsUs=" + iconsUs + " panelUs=" + panelUs + " thumbsUs=" + thumbsUs
                    + " chromeUs=" + chromeUs + " revealUs=" + revealUs + " totalUs=" + totalUs
                    + " newIcons=" + (_iconQueuedCount - perfIconCacheBefore) + " apps=" + _apps.Count
                    + " chromeReuse=" + reuseChrome + ChromeStageSummary());
            }
            Log("session start, apps=" + _apps.Count + " scale=" + _scale.ToString("0.##")
                + " panel=" + _layout.panelW + "x" + _layout.panelH + " tile=" + _layout.tileW + "x" + _layout.tileH
                + " firstPaintMs=" + (totalUs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " waitMs=" + perfQueue + " iconCache=" + _iconCache.Count);
        }

        static bool SortSessionEntries(IntPtr foreground, List<AppEntry> entries, bool foregroundWasObserved)
        {
            var current = entries.Find(e => e.ReprHwnd == foreground);
            IntPtr pin = current == null ? IntPtr.Zero : foreground;

            // If Alt+Tab beat the foreground notifications, a window that has
            // never been seen by the hook normally sits right behind the new
            // foreground window. Recover that slot without changing history
            // or making a topmost window look recent just because it floats.
            AppEntry previous = null;
            if (!foregroundWasObserved && current != null && !current.Topmost)
            {
                foreach (var entry in entries)
                {
                    if (entry == current || entry.Topmost || entry.Rank <= current.Rank) continue;
                    if (previous == null || entry.Rank < previous.Rank) previous = entry;
                }
            }
            entries.Sort(delegate(AppEntry a, AppEntry b)
            {
                int ka = Logic.AppSortKey(a, pin), kb = Logic.AppSortKey(b, pin);
                return ka != kb ? ka.CompareTo(kb) : a.Rank.CompareTo(b.Rank);
            });
            if (previous != null)
            {
                entries.Remove(previous);
                entries.Insert(1, previous);
            }
            return current != null;
        }

        static void InvalidateOverlayCache()
        {
            _panelHasBounds = false;
            _panelHasRgn = false;
            _chromeSubmittedOnce = false;
            _submittedChromeSlot = null;
            foreach (var slot in _chromeSlots) slot.PageValid = false;
            ClearHeaderBitmapCache();
        }

        static void EnsurePanelBackColor()
        {
            if (_panel == null || !_panel.IsHandleCreated) return;
            Color bg = PanelFillC(_sessionLight);
            if (!_panelHasBg || _panelBg.ToArgb() != bg.ToArgb())
            {
                _panel.BackColor = bg;
                _panelBg = bg;
                _panelHasBg = true;
            }
        }

        static void EnsurePanelRegion()
        {
            if (_panel == null || !_panel.IsHandleCreated) return;
            int w = _layout.panelW, h = _layout.panelH;
            int corner = 2 * Logic.Scaled(_scale, 8);
            if (!_panelHasRgn || w != _panelRgnW || h != _panelRgnH || corner != _panelRgnCorner)
            {
                IntPtr rgn = NativeMethods.CreateRoundRectRgn(0, 0, w + 1, h + 1, corner, corner);
                if (rgn != IntPtr.Zero)
                {
                    if (NativeMethods.SetWindowRgn(_panel.Handle, rgn, false))
                    {
                        _panelRgnW = w; _panelRgnH = h; _panelRgnCorner = corner;
                        _panelHasRgn = true;
                    }
                    else NativeMethods.DeleteObject(rgn);
                }
            }
        }

        static void PreparePanel(bool applyBoundsAndRegion = true)
        {
            if (_panel == null || !_panel.IsHandleCreated) return;
            EnsurePanelBackColor();
            if (!applyBoundsAndRegion) return;
            int x = _layout.panelX, y = _layout.panelY, w = _layout.panelW, h = _layout.panelH;
            if (!_panelHasBounds || x != _panelAppliedX || y != _panelAppliedY || w != _panelAppliedW || h != _panelAppliedH)
            {
                // Keep the panel hidden until thumbnails and layered chrome are ready.
                NativeMethods.SetWindowPos(_panel.Handle, IntPtr.Zero, x, y, w, h,
                    0x0010 /*SWP_NOACTIVATE*/ | 0x0004 /*SWP_NOZORDER*/);
                _panelAppliedX = x; _panelAppliedY = y; _panelAppliedW = w; _panelAppliedH = h;
                _panelHasBounds = true;
            }
            EnsurePanelRegion();
        }

        static void RevealOverlay()
        {
            if (_panel == null || !_panel.IsHandleCreated || _chrome == null || !_chrome.IsHandleCreated) return;
            EnsurePanelRegion();
            IntPtr chrome = _chrome.Handle, panel = _panel.Handle;
            bool panelPlaced = _panelHasBounds
                && _panelAppliedX == _layout.panelX && _panelAppliedY == _layout.panelY
                && _panelAppliedW == _layout.panelW && _panelAppliedH == _layout.panelH;
            uint panelFlags = 0x0010 | 0x0040 /*NOACTIVATE|SHOWWINDOW*/
                | (panelPlaced ? 0x0001 | 0x0002 /*NOSIZE|NOMOVE*/ : 0u);
            IntPtr hdwp = NativeMethods.BeginDeferWindowPos(2);
            if (hdwp != IntPtr.Zero)
            {
                hdwp = NativeMethods.DeferWindowPos(hdwp, chrome, IntPtr.Zero, 0, 0, 0, 0,
                    0x0001 | 0x0002 | 0x0010 | 0x0040 /*NOSIZE|NOMOVE|NOACTIVATE|SHOWWINDOW*/);
                if (hdwp != IntPtr.Zero)
                    hdwp = NativeMethods.DeferWindowPos(hdwp, panel, chrome,
                        _layout.panelX, _layout.panelY, _layout.panelW, _layout.panelH, panelFlags);
                if (hdwp != IntPtr.Zero && !NativeMethods.EndDeferWindowPos(hdwp)) hdwp = IntPtr.Zero;
            }
            if (hdwp == IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(chrome, IntPtr.Zero, 0, 0, 0, 0,
                    0x0001 | 0x0002 | 0x0010 | 0x0040);
                NativeMethods.SetWindowPos(panel, chrome,
                    _layout.panelX, _layout.panelY, _layout.panelW, _layout.panelH, panelFlags);
            }
            _panelAppliedX = _layout.panelX; _panelAppliedY = _layout.panelY;
            _panelAppliedW = _layout.panelW; _panelAppliedH = _layout.panelH;
            _panelHasBounds = true;
        }

        static void MoveIndex(int delta)
        {
            var sw = Stopwatch.StartNew();
            _index = ((_index + delta) % _apps.Count + _apps.Count) % _apps.Count;
            int ps = Logic.PageStartFor(_index, _apps.Count, _layout.pageSize);
            if (!_overlayRevealed)
            {
                _pageStart = ps;
                if (_revealDelayTimer != null) _revealDelayTimer.Stop();
                ShowSessionOverlay();
                long revealTicks = sw.ElapsedTicks;
                _moveCount++;
                _moveTotalTicks += revealTicks;
                if (revealTicks > _moveMaxTicks) _moveMaxTicks = revealTicks;
                return;
            }
            if (ps != _pageStart)
            {
                _pageStart = ps;
                RegisterThumbnails();
                RenderChrome(true, true);
            }
            else RenderChrome(false, true);
            long ticks = sw.ElapsedTicks;
            _moveCount++;
            _moveTotalTicks += ticks;
            if (ticks > _moveMaxTicks) _moveMaxTicks = ticks;
        }

        static readonly Queue<IntPtr> _pendingUnregisterThumbs = new Queue<IntPtr>();

        static void DrainPendingUnregisterThumbs()
        {
            while (_pendingUnregisterThumbs.Count > 0)
            {
                IntPtr t = _pendingUnregisterThumbs.Dequeue();
                if (t != IntPtr.Zero)
                {
                    try { NativeMethods.DwmUnregisterThumbnail(t); } catch { }
                }
            }
        }

        static void RegisterThumbnails()
        {
            DrainPendingUnregisterThumbs();
            UnregisterThumbnails();
            int pageEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
            for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
            {
                var app = _apps[i];
                NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                NativeMethods.RECT pv = Logic.PreviewRect(ref _layout, tile);
                app.Thumb = IntPtr.Zero;
                // Only cloaked windows are skipped (parked on another virtual
                // desktop, or hidden by the app itself: no DWM content at
                // all) - the paint path draws a large icon for those.
                //
                // Minimized windows are NOT skipped any more. DWM keeps their
                // last composed content and reports the restored source size,
                // so they thumbnail just like any other window; skipping them
                // is what left most tiles blank on a machine where most
                // windows sit minimized.
                if (IsCloaked(app.ReprHwnd))
                {
                    Log("  thumb: no content (cloaked) for 0x" + app.ReprHwnd.ToInt64().ToString("X"));
                    continue;
                }
                IntPtr tid;
                if (NativeMethods.DwmRegisterThumbnail(_panel.Handle, app.ReprHwnd, out tid) != 0 || tid == IntPtr.Zero)
                {
                    Log("  thumb: DwmRegisterThumbnail failed for 0x" + app.ReprHwnd.ToInt64().ToString("X")
                        + " [" + ClassNameOf(app.ReprHwnd) + "]");
                    continue;
                }
                _thumbs.Add(tid);

                NativeMethods.RECT client = new NativeMethods.RECT();
                NativeMethods.SIZE srcSize;
                bool clientOnly = !NativeMethods.IsIconic(app.ReprHwnd) && NativeMethods.GetClientRect(app.ReprHwnd, out client);
                if (clientOnly) clientOnly = client.Right - client.Left > 0 && client.Bottom - client.Top > 0;
                if (clientOnly)
                {
                    srcSize.cx = client.Right - client.Left;
                    srcSize.cy = client.Bottom - client.Top;
                }
                else if (NativeMethods.DwmQueryThumbnailSourceSize(tid, out srcSize) != 0)
                {
                    srcSize.cx = 0; srcSize.cy = 0;
                }

                if (srcSize.cx <= 0 || srcSize.cy <= 0)
                {
                    // Nothing to show: drop the thumbnail and let the paint
                    // path fall back to the icon rather than stretching a
                    // degenerate source over the whole tile.
                    NativeMethods.DwmUnregisterThumbnail(tid);
                    _thumbs.RemoveAt(_thumbs.Count - 1);
                    continue;
                }
                app.Thumb = tid;

                NativeMethods.RECT avail = new NativeMethods.RECT { Left = 0, Top = 0, Right = srcSize.cx, Bottom = srcSize.cy };
                if (clientOnly)
                {
                    int ix = Math.Min(2, (avail.Right - avail.Left) / 4);
                    int iy = Math.Min(2, (avail.Bottom - avail.Top) / 4);
                    avail.Left += ix; avail.Right -= ix;
                    avail.Top += iy; avail.Bottom -= iy;
                }
                NativeMethods.RECT rcSrc = Logic.CoverSource(pv, avail);

                var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = 0x1 | 0x2 | 0x4 | 0x8 | 0x10, // DEST|SOURCE|OPACITY|VISIBLE|CLIENTONLY
                    rcDestination = pv,
                    rcSource = rcSrc,
                    opacity = 255,
                    fVisible = true,
                    fSourceClientAreaOnly = clientOnly
                };
                NativeMethods.DwmUpdateThumbnailProperties(tid, ref props);
            }
        }

        static void UnregisterThumbnails()
        {
            foreach (var t in _thumbs) { try { NativeMethods.DwmUnregisterThumbnail(t); } catch { } }
            _thumbs.Clear();
            // Keep the entries in sync: RenderChrome decides between a live
            // thumbnail and the icon fallback by looking at app.Thumb.
            foreach (var e in _apps) e.Thumb = IntPtr.Zero;
        }

        // The overlay never owns foreground; hiding it needs no handback.
        static void HideOverlay(bool asyncThumbs = false)
        {
            bool panelUp = _panel != null && _panel.IsHandleCreated && NativeMethods.IsWindowVisible(_panel.Handle);
            bool chromeUp = _chrome != null && _chrome.IsHandleCreated && NativeMethods.IsWindowVisible(_chrome.Handle);
            if (!panelUp && !chromeUp && _thumbs.Count == 0) return;
            const uint hideFlags = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0080 /*NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|HIDEWINDOW*/;
            if (panelUp || chromeUp)
            {
                int count = (panelUp ? 1 : 0) + (chromeUp ? 1 : 0);
                IntPtr hdwp = NativeMethods.BeginDeferWindowPos(count);
                if (hdwp != IntPtr.Zero && chromeUp)
                    hdwp = NativeMethods.DeferWindowPos(hdwp, _chrome.Handle, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                if (hdwp != IntPtr.Zero && panelUp)
                    hdwp = NativeMethods.DeferWindowPos(hdwp, _panel.Handle, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                if (hdwp == IntPtr.Zero || !NativeMethods.EndDeferWindowPos(hdwp))
                {
                    if (chromeUp) NativeMethods.SetWindowPos(_chrome.Handle, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                    if (panelUp) NativeMethods.SetWindowPos(_panel.Handle, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                }
            }
            if (asyncThumbs && _thumbs.Count > 0 && _msg != null && !_msg.IsDisposed && _msg.IsHandleCreated)
            {
                for (int i = 0; i < _thumbs.Count; i++)
                    if (_thumbs[i] != IntPtr.Zero) _pendingUnregisterThumbs.Enqueue(_thumbs[i]);
                _thumbs.Clear();
                foreach (var e in _apps) e.Thumb = IntPtr.Zero;
                Post(NativeMethods.WM_APP_UNREGISTER_THUMBS);
            }
            else
            {
                UnregisterThumbnails();
                DrainPendingUnregisterThumbs();
            }
        }

        static void Commit()
        {
            // Reentrancy + idempotency guard: ForceForeground pumps messages
            // (Application.DoEvents), and the pump can deliver a second commit
            // trigger (watchdog tick / queued WM_APP_COMMIT). Without this
            // guard the nested Commit ran to completion (activated the target,
            // ended the session) and the outer one then kept retrying against
            // the changed world, failed, and executed the failure fallback -
            // handing the foreground right back to the source window (the
            // "To Do stays in front" bug).
            if (_committing) { Log("commit swallowed: reentrant"); return; }
            if (!_session) return;
            if (_apps.Count == 0) { Cancel(); return; }
            // Disarm every session-scoped trigger BEFORE doing any work: from
            // here on the watchdog and every queued WM_APP_* message no-ops on
            // the !_session check, so no nested trigger (pumped in via
            // ForceForeground's DoEvents) can run a second teardown underneath
            // us. Window Hopper achieves the same by killing its timer as the
            // first act of Commit. _committing stays as belt-and-braces.
            SetSessionActive(false);
            if (_revealDelayTimer != null) _revealDelayTimer.Stop();
            _committing = true;
            _handoffLastReleaseTime = 0;
            _handoffInterveningInput = false;
            bool armWatermark = false;
            try
            {
                var app = _apps[_index];
                IntPtr sourceForDeferred = NativeMethods.GetForegroundWindow();
                IntPtr historySource = _sessionForeground;
                var inputBeforeHandoff = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
                bool inputBeforeHandoffKnown = NativeMethods.GetLastInputInfo(ref inputBeforeHandoff);
                IntPtr entryTarget = app.ReprHwnd;
                IntPtr target = ResolveActivationTarget(entryTarget);
                string targetExe = app.Exe;
                if (ForegroundIs(target) && !NativeMethods.IsIconic(target))
                {
                    CancelDeferredActivation();
                    HideOverlay(true);
                    EndSession(false, true);
                    IntPtr currentNorm = NormalizeForeground(target);
                    if (currentNorm != IntPtr.Zero && historySource != IntPtr.Zero && currentNorm != historySource)
                        RememberActivation(historySource, currentNorm);
                    HealthLog("activation-trace result target=0x" + target.ToInt64().ToString("X")
                        + " foreground=0x" + NativeMethods.GetForegroundWindow().ToInt64().ToString("X")
                        + " skipped=already-foreground");
                    if (_log != null)
                        Log("commit -> no-op: target already foreground 0x" + target.ToInt64().ToString("X"));
                    return;
                }
                HealthLog("activation-trace commit target=0x" + target.ToInt64().ToString("X")
                    + " source=0x" + NativeMethods.GetForegroundWindow().ToInt64().ToString("X")
                    + " index=" + _index + " count=" + _apps.Count);
                long tCommit0 = Stopwatch.GetTimestamp();
                var activateWatch = Stopwatch.StartNew();
                bool singleHop = true;
                long claimTicks = 0;
                bool ok = ForceForeground(target);
                bool deferred = _lastActivationDeferred;
                if (!ok && !deferred && !_shellActivationRequested
                    && _overlayRevealed && _panel != null && _panel.IsHandleCreated
                    && NativeMethods.IsWindowVisible(_panel.Handle))
                {
                    singleHop = false;
                    long tClaim0 = Stopwatch.GetTimestamp();
                    SyncInputSource(sourceForDeferred);
                    ClaimForegroundForHandoff();
                    claimTicks = Stopwatch.GetTimestamp() - tClaim0;
                    ok = ForceForeground(target);
                    deferred = _lastActivationDeferred;
                }
                if (!ok && !deferred && !_shellActivationRequested && NativeMethods.IsWindow(entryTarget))
                {
                    IntPtr retryTarget = ResolveActivationTarget(entryTarget);
                    if (retryTarget != target && NativeMethods.IsWindow(retryTarget))
                    {
                        HealthLog("activation-trace target changed from=0x" + target.ToInt64().ToString("X")
                            + " to=0x" + retryTarget.ToInt64().ToString("X"));
                        target = retryTarget;
                        ok = ForceForeground(target);
                        deferred = _lastActivationDeferred;
                    }
                }
                long tSwitchEnd = Stopwatch.GetTimestamp();
                HideOverlay(true);
                long tHideEnd = Stopwatch.GetTimestamp();
                if (!ok && !deferred) ok = ForegroundIs(target);
                if (!ok && !deferred && _shellWakeAppId != null)
                {
                    IntPtr landed;
                    if (UwpForegroundLanded(target, _shellWakeAppId, out landed))
                    {
                        _landedUwpFrame = landed;
                        ok = true;
                    }
                }
                if (!ok && !deferred && !_shellActivationRequested) ok = WaitForForegroundLanding(target);
                long tLandEnd = Stopwatch.GetTimestamp();
                int activateMs = (int)activateWatch.ElapsedMilliseconds;
                bool keepHandoffMouseHook = deferred && inputBeforeHandoffKnown && _mouseHook != IntPtr.Zero;
                EndSession(keepHandoffMouseHook, true);
                if (deferred)
                {
                    if (IsOwnWindow(NativeMethods.GetForegroundWindow()) && NativeMethods.IsWindow(sourceForDeferred))
                        NativeMethods.SetForegroundWindow(sourceForDeferred);
                    if (keepHandoffMouseHook)
                        QueueDeferredActivation(target, sourceForDeferred, inputBeforeHandoff.dwTime);
                    else HealthLog(inputBeforeHandoffKnown
                        ? "activation-deferred rejected=mouse-hook-unavailable"
                        : "activation-deferred rejected=input-unavailable");
                    activateMs = (int)activateWatch.ElapsedMilliseconds;
                }
                IntPtr fgAfter = NativeMethods.GetForegroundWindow();
                if (!ok && !deferred && !_shellActivationRequested && IsOwnWindow(fgAfter) && NativeMethods.IsWindow(sourceForDeferred))
                {
                    HealthLog("activation-trace restoring source after failed hand-over fg=0x"
                        + fgAfter.ToInt64().ToString("X"));
                    NativeMethods.SetForegroundWindow(sourceForDeferred);
                }
                IntPtr now = NativeMethods.GetForegroundWindow();
                if (ok && !deferred)
                {
                    RememberActivation(_lastResolvedSource != IntPtr.Zero ? _lastResolvedSource : historySource,
                        _landedUwpFrame != IntPtr.Zero ? _landedUwpFrame : target);
                    armWatermark = true;
                }
                double stageMs = 1000.0 / Stopwatch.Frequency;
                double usPerTick = 1000000.0 / Stopwatch.Frequency;
                long switchTicks = (tSwitchEnd - tCommit0) - claimTicks;
                long hideTicks = tHideEnd - tSwitchEnd;
                long landTicks = tLandEnd - tHideEnd;
                long totalTicks = tLandEnd - tCommit0;
                HealthLog("activation-trace result target=0x" + target.ToInt64().ToString("X")
                    + " foreground=0x" + now.ToInt64().ToString("X") + " ok=" + ok
                    + " path=" + _lastFocusPath + " singleHop=" + singleHop + " elapsed=" + activateMs
                    + " claimUs=" + ((long)(claimTicks * usPerTick))
                    + " switchUs=" + ((long)(switchTicks * usPerTick))
                    + " hideUs=" + ((long)(hideTicks * usPerTick))
                    + " landUs=" + ((long)(landTicks * usPerTick))
                    + " totalUs=" + ((long)(totalTicks * usPerTick))
                    + " claimMs=" + (claimTicks * stageMs).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + " switchMs=" + (switchTicks * stageMs).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + " landMs=" + (landTicks * stageMs).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                // activateMs covers the whole activation attempt after the
                // overlay is already hidden: restore wait, queue attaches, the
                // SetFocus of the selected window, retries and the bounded
                // landing check. Focus/caret problems live in here.
                if (_log != null)
                    Log("commit -> 0x" + target.ToInt64().ToString("X") + " " + LogText(Path.GetFileName(targetExe))
                        + " sfw=" + (ok ? "ok" : "FAILED") + " activateMs=" + activateMs
                        + " forcedFocus=0x" + _lastActivationFocus.ToInt64().ToString("X")
                        + " focusPath=" + _lastFocusPath
                        + " postFocus=" + _lastPostFocus
                        + " fgNow=0x" + now.ToInt64().ToString("X") + " [" + ClassNameOf(now) + "]");
            }
            finally
            {
                if (!_session && !_deferredPending && !_swallowMouseUp) UninstallMouseHook();
                FinishForegroundHandoff(armWatermark);
                // Replay a Tab the hook swallowed while this commit was in
                // flight. Posted, not called, so the pump runs it only after
                // this frame is fully unwound.
                if (_pendingStart)
                {
                    _pendingStart = false;
                    PostAt(NativeMethods.WM_APP_START, _pendingReverse ? 1 : 0);
                }
                if (_exitRequested) Post(NativeMethods.WM_APP_EXIT);
            }
        }

        // fg == 0 after a failed activation is NOT "nobody holds the focus" -
        // it is the system's mid-transition state while the SetForegroundWindow
        // ForceForeground kicked off is still in flight. Measured on this
        // machine (elevated probe against the LoL window): the transition
        // completes 19-110ms after the call. The old code read fg==0 as
        // "focus-dead" and immediately SetForegroundWindow'd the SOURCE back,
        // actively canceling the activation it had just requested - which is
        // the confirmed root cause of "switching TO the game needs a second
        // Alt+Tab" (4/4 failures in the 2026-09-10 log, each ending in
        // "commit fallback: restoring source" 1ms after force-fg FAILED).
        //
        // So: wait in bounded chunks (Sleep + DoEvents keeps the low-level
        // hooks serviced) and re-check. If a foreign window instead ends up
        // solidly holding the foreground (3 consecutive readings), the
        // transition resolved elsewhere and waiting longer is pointless -
        // leave it alone, exactly like the fallback below does.
        static bool WaitForForegroundLanding(IntPtr target)
        {
            const int budgetMs = 300;
            HideOverlay();   // no-op when FF's slow path already hid it; covers the IsWindow-false early-out path
            var sw = Stopwatch.StartNew();
            string lastFg = "0x0";
            int foreignRun = 0;
            while (sw.ElapsedMilliseconds < budgetMs)
            {
                System.Threading.Thread.Sleep(10);
                Application.DoEvents();
                IntPtr now = NativeMethods.GetForegroundWindow();
                if (ForegroundIs(target))
                {
                    Log("  commit: late landing of 0x" + target.ToInt64().ToString("X")
                        + " after " + sw.ElapsedMilliseconds + "ms");
                    return true;
                }
                if (now != IntPtr.Zero && !IsOwnWindow(now))
                {
                    lastFg = "0x" + now.ToInt64().ToString("X") + " [" + ClassNameOf(now) + "]";
                    if (++foreignRun >= 3) break;   // ~30ms: another window solidly won the transition
                }
                else foreignRun = 0;
            }
            Log("  commit: no late landing within " + budgetMs + "ms, fg last seen at " + lastFg);
            return false;
        }

        static void Cancel()
        {
            // Same reentrancy guard as Commit: a nested Cancel (pumped in via
            // the DoEvents below or inside ForceForeground) would tear the
            // session down under an in-flight Commit's feet.
            if (_committing) { Log("cancel swallowed: reentrant"); return; }
            if (!_session) return;
            _committing = true;
            try
            {
                EndSession();
                Log("cancel");
            }
            finally
            {
                _committing = false;
                ReconcileForeground(true);
                if (_exitRequested) Post(NativeMethods.WM_APP_EXIT);
            }
        }


        static System.Windows.Forms.Timer CreateSessionWatchdog()
        {
            var timer = new System.Windows.Forms.Timer { Interval = 30 };
            timer.Tick += delegate
            {
                if (_session && !AltDown()) Commit();
            };
            return timer;
        }

        static void SetSessionActive(bool active)
        {
            _session = active;
            if (_sessionWatchdog != null) _sessionWatchdog.Enabled = active;
        }

        static void EndSession(bool keepMouseHook = false, bool asyncThumbs = false)
        {
            // Reentrancy guard first: the watchdog timer must not re-enter
            // Commit/Cancel while we tear down.
            SetSessionActive(false);
            if (_revealDelayTimer != null) _revealDelayTimer.Stop();
            _overlayRevealed = false;
            _navKeysDownMask = 0;
            UpdateHookHealthTimerInterval();
            if (_moveCount > 0)
            {
                double freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1.0;
                double avgMs = (_moveTotalTicks * 1000.0) / (_moveCount * freq);
                double maxMs = (_moveMaxTicks * 1000.0) / freq;
                HealthLog("perf moves count=" + _moveCount
                    + " avgMs=" + avgMs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                    + " maxMs=" + maxMs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                _moveCount = 0; _moveTotalTicks = 0; _moveMaxTicks = 0;
            }
            if (_refreshTimer != null) _refreshTimer.Stop();
            if (_iconRefreshTimer != null) _iconRefreshTimer.Stop();
            // Keep the mouse hook when a swallowed down still owes us its
            // up (or a deferred activation owes us its observer); the
            // latch is consumed or expires in MouseHookProc.
            if (!keepMouseHook && !_swallowMouseUp) UninstallMouseHook();
            HideOverlay(asyncThumbs);
            foreach (var e in _apps)
            {
                // Icons are owned by the per-exe cache, NOT by the session:
                // they survive so the next Alt+Tab does not pay for another
                // WM_GETICON round-trip into every other process.
                e.Icon = null;
            }
            _apps.Clear();
            _sessionForeground = IntPtr.Zero;
            _sessionForegroundExe = null;
        }

        // Give up on the cycle without switching anywhere: used when the
        // refresh finds there is nothing left to switch to.
        static void AbortSession()
        {
            if (_committing) { Log("abort swallowed: reentrant"); return; }
            _committing = true;
            try
            {
                EndSession();
                Log("session aborted: no windows left");
            }
            finally
            {
                _committing = false;
                ReconcileForeground(true);
                if (_exitRequested) Post(NativeMethods.WM_APP_EXIT);
            }
        }

        // ================= live refresh =================
        // The cycle is a snapshot, but the desktop does not stop: a window
        // can be closed (or hidden) while the overlay is up, and the bar has
        // to follow. The check itself is deliberately cheap - a couple of
        // user32 queries per entry - and the expensive part (re-enumerate,
        // relayout, re-register thumbnails, repaint) only runs when something
        // actually changed, which is rare.
        static void RefreshTick()
        {
            if (!_session || _committing || !_overlayRevealed) return;
            for (int i = 0; i < _apps.Count; i++)
            {
                IntPtr h = _apps[i].ReprHwnd;
                if (!NativeMethods.IsWindow(h) || !NativeMethods.IsWindowVisible(h) || HasDisqualifyingCloak(h))
                {
                    Log("refresh: entry \"" + LogText(_apps[i].Title) + "\" is gone");
                    RefreshEntries();
                    return;
                }
            }
        }

        static void RefreshEntries()
        {
            if (_committing) return;
            var perfWatch = Stopwatch.StartNew();
            var fresh = EnumerateEntries(_sessionForeground, _sessionForegroundExe);
            long perfEnumerate = perfWatch.ElapsedMilliseconds;
            if (fresh.Count == 0) { AbortSession(); return; }

            string selKey = _index >= 0 && _index < _apps.Count ? _apps[_index].Key : null;

            // Surviving entries keep their slot: match the fresh snapshot
            // against the running order by key, then append genuinely new
            // entries at the end. Re-indexing from scratch would reshuffle
            // the bar under the user's finger.
            var byKey = new Dictionary<string, AppEntry>(StringComparer.Ordinal);
            foreach (var f in fresh) byKey[f.Key] = f;

            var merged = new List<AppEntry>(fresh.Count);
            foreach (var old in _apps)
            {
                AppEntry f;
                if (!byKey.TryGetValue(old.Key, out f)) continue;
                byKey.Remove(old.Key);
                // Same exe => same icon; carry the cached one over instead of
                // re-querying the window.
                f.Icon = old.Icon;
                old.Icon = null;
                merged.Add(f);
            }
            foreach (var kv in byKey)
            {
                kv.Value.Icon = CachedIcon(kv.Value.Exe, kv.Value.ReprHwnd);
                merged.Add(kv.Value);
            }
            // Entries left over in the old list died with their window; their
            // icons belong to the cache (never disposed by a session), so
            // there is nothing to release here.
            _apps = merged;
            int idx = -1;
            if (selKey != null)
                for (int i = 0; i < _apps.Count; i++)
                    if (_apps[i].Key == selKey) { idx = i; break; }
            // The selected entry died while the overlay was up. Slot 0 is the
            // CURRENT app, so leaving the index there meant releasing Alt
            // activated the window the user was already in - the overlay
            // appeared to do nothing at all. Move to slot 1 (the most recent
            // other app) whenever there is one.
            if (idx < 0) idx = _apps.Count > 1 ? 1 : 0;
            _index = idx;
            long perfMerge = perfWatch.ElapsedMilliseconds;

            _sessionLight = LightTheme();
            _sessionAccent = AccentColor();
            Logic.ComputeLayout(_work, _apps.Count, _scale, ref _layout);
            _pageStart = Logic.PageStartFor(_index, _apps.Count, _layout.pageSize);
            bool alreadyVisible = _panel != null && _panel.IsHandleCreated
                && NativeMethods.IsWindowVisible(_panel.Handle);
            PreparePanel(!alreadyVisible);
            UpdatePanelRect();
            long perfPanel = perfWatch.ElapsedMilliseconds;
            RegisterThumbnails();
            long perfThumbs = perfWatch.ElapsedMilliseconds;
            RenderChrome(true, false);
            long perfChrome = perfWatch.ElapsedMilliseconds;
            RevealOverlay();
            long perfReveal = perfWatch.ElapsedMilliseconds;
            HealthLog("perf refresh enum=" + perfEnumerate + " mergeIcons=" + (perfMerge - perfEnumerate)
                + " panel=" + ((perfPanel - perfMerge) + (perfReveal - perfChrome)) + " thumbs=" + (perfThumbs - perfPanel)
                + " chrome=" + (perfChrome - perfThumbs)
                + " total=" + perfWatch.ElapsedMilliseconds + " apps=" + _apps.Count);
            Log("refresh: " + _apps.Count + " entries, index=" + _index
                + ", panel=" + _layout.panelW + "x" + _layout.panelH
                + " rows=" + _layout.rows + " cols=" + _layout.cols);
        }

        static bool ForegroundIs(IntPtr hwnd)
        {
            IntPtr now = NativeMethods.GetForegroundWindow();
            if (now == IntPtr.Zero) return false;
            if (now == hwnd) return NativeMethods.IsWindowEnabled(hwnd);
            // When activating an owned modal popup, its disabled root is not
            // an equivalent foreground target: it cannot receive input.
            IntPtr root = OwnerChainRoot(hwnd);
            if (root != hwnd && !NativeMethods.IsWindowEnabled(root)) return false;
            return RepresentativeOf(now) == hwnd || RepresentativeOf(hwnd) == now;
        }

        static IntPtr ResolveActivationTarget(IntPtr hwnd)
        {
            if (!NativeMethods.IsWindow(hwnd) || NativeMethods.IsWindowEnabled(hwnd)) return hwnd;
            IntPtr root = OwnerChainRoot(hwnd);
            // A disabled entry can be an owned popup whose real owner is hidden.
            // The modal dialog belongs to that owner, not to the popup, so
            // starting the walk at the popup makes GetLastActivePopup return the
            // popup itself and the loop stops before the modal is reached.
            // Starting at the chain root fixes that case; when hwnd already is
            // the root (ordinary disabled main window) it is unchanged.
            IntPtr current = root != IntPtr.Zero ? root : hwnd;
            for (int hops = 0; hops < 32; hops++)
            {
                IntPtr popup = NativeMethods.GetLastActivePopup(current);
                if (popup == IntPtr.Zero || popup == current || !NativeMethods.IsWindow(popup)
                    || OwnerChainRoot(popup) != root) break;
                if (NativeMethods.IsWindowVisible(popup) && NativeMethods.IsWindowEnabled(popup)) return popup;
                current = popup;
            }
            return hwnd;
        }

        // True when hwnd belongs to this process (panel / chrome / msg window).
        // Used by Commit's fallback: foreground parked on one of our own
        // windows counts as "nobody holds it" and may be reclaimed.
        static bool IsOwnWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            return pid != 0 && pid == (uint)ProcessId;
        }

        // Window Hopper activation: attach to the current foreground thread
        // before raising the target; detach before pumping messages or logging.
        static IntPtr _lastActivationFocus;
        // Where the target's own focus ended up after a successful hand-over:
        // "child" (a real control - typing, and therefore any IME composition,
        // continues), "frame" (only the top-level window), "none", "other",
        // "unreadable". Recorded as evidence rather than inferred.
        static string _lastPostFocus = "?";
        // Set when the queue-restore SetFocus was deliberately skipped because
        // only the top-level frame was known; drives the legacy fallback.
        static bool _skippedFrameFocus;
        // The window a protected-shell dismissal actually left in front, when
        // that differs from the handle captured before the claim. The hand-over
        // history must record the window the user was really in: a dismissed
        // Start/Search surface is a CoreWindow that no session entry can match,
        // so recording it would silently fall back to Z-order for slot 1.
        static IntPtr _lastResolvedSource;
        // Which branch the focus decision took: "gti-child" (the target's own
        // focused child was readable and focus was restored to it),
        // "skip-frame" (nothing better than the frame was known, so focus was
        // left alone), "retry-frame" / "target-attach-retry" (a fallback ran).
        // Logged verbatim so the chosen path is never guessed at.
        static string _lastFocusPath = "?";

        // The current foreground application may deny a direct switch even
        // when its input queue is attached. Claim foreground for our visible
        // switcher first, then hand foreground to the selected window.
        static bool ClaimForegroundForHandoff()
        {
            if (_panel == null || !_panel.IsHandleCreated) return false;
            IntPtr panel = _panel.Handle;
            bool requested = NativeMethods.SetForegroundWindow(panel);
            bool claimed = NativeMethods.GetForegroundWindow() == panel;
            if (!claimed)
            {
                uint current = NativeMethods.GetCurrentThreadId();
                uint source = InputQueueThread(NativeMethods.GetForegroundWindow());
                bool attached = source != 0 && source != current && NativeMethods.AttachThreadInput(current, source, true);
                try
                {
                    if (attached)
                    {
                        requested = NativeMethods.SetForegroundWindow(panel);
                        claimed = NativeMethods.GetForegroundWindow() == panel;
                    }
                }
                finally { if (attached) NativeMethods.AttachThreadInput(current, source, false); }
            }
            bool staked = false;
            if (!claimed)
            {
                // Nothing was joinable: take the other documented route, the
                // "last input process" claim, and ask once more.
                staked = StakeInputClaim();
                requested = NativeMethods.SetForegroundWindow(panel);
                claimed = NativeMethods.GetForegroundWindow() == panel;
            }
            HealthLog("activation-trace panel claim requested=" + requested + " claimed=" + claimed
                + " staked=" + staked);
            return claimed;
        }

        // SetForegroundWindow is granted to the process that received the last
        // input event as well as to the foreground process. When the
        // foreground queue cannot be joined - a UWP frame thread refuses
        // AttachThreadInput with ERROR_ACCESS_DENIED - this is the only lever
        // left, and it is what v1.1.1 shipped for exactly this case.
        // F24 is deliberate: no application binds it, it is part of no
        // shortcut, and KeyInput tags it with ReplayInputTag so the low-level
        // hook passes it straight through instead of swallowing it.
        static bool StakeInputClaim()
        {
            var inputs = new NativeMethods.INPUT[]
            {
                KeyInput(0x87 /*VK_F24*/, false),
                KeyInput(0x87 /*VK_F24*/, true),
            };
            return NativeMethods.SendInput((uint)inputs.Length, inputs,
                Marshal.SizeOf(typeof(NativeMethods.INPUT))) == inputs.Length;
        }

        // Wait off the message-pump thread for a hung target.
        // A later user action supersedes this deferred activation.
        static bool _lastActivationDeferred;
        static bool _deferredPending;
        static int _deferredGeneration;
        static uint _deferredLastReleaseTime;
        static uint _handoffLastReleaseTime;
        static bool _handoffInterveningInput;

        static void CancelDeferredActivation(bool keepMouseHook = false)
        {
            if (!_deferredPending) return;
            _deferredPending = false;
            Interlocked.Increment(ref _deferredGeneration);
            if (!_session && !keepMouseHook) UninstallMouseHook();
        }

        static bool DeferredIdentity(IntPtr hwnd, out uint pid, out uint tid, out long started)
        {
            pid = 0; tid = 0; started = 0;
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
            tid = NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || tid == 0) return false;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                    started = p.StartTime.ToUniversalTime().Ticks;
                return true;
            }
            catch { return false; }
        }

        static bool DeferredIdentityMatches(IntPtr hwnd, uint pid, uint tid, long started)
        {
            uint actualPid, actualTid; long actualStart;
            return DeferredIdentity(hwnd, out actualPid, out actualTid, out actualStart)
                && actualPid == pid && actualTid == tid && actualStart == started;
        }

        static bool DeferredInputUnchanged(uint initial)
        {
            var input = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
            if (!NativeMethods.GetLastInputInfo(ref input)) return false;
            if (input.dwTime == initial || (_deferredLastReleaseTime != 0 && input.dwTime == _deferredLastReleaseTime)) return true;
            // The watchdog's tagged F24-up is our own input. Its pre-probe
            // marker must still equal the baseline to exclude intervening input.
            return input.dwTime == _lastProbeInputTime
                && (_lastCheckedInputTime == initial
                    || (_deferredLastReleaseTime != 0 && _lastCheckedInputTime == _deferredLastReleaseTime));
        }

        static void QueueDeferredActivation(IntPtr target, IntPtr source, uint baseline)
        {
            CancelDeferredActivation(true);
            var input = new NativeMethods.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.LASTINPUTINFO)) };
            if (!NativeMethods.GetLastInputInfo(ref input) || _handoffInterveningInput
                || (input.dwTime != baseline && (_handoffLastReleaseTime == 0 || input.dwTime != _handoffLastReleaseTime))
                || _msg == null || _msg.IsDisposed)
            {
                UninstallMouseHook();
                HealthLog("activation-deferred rejected=input-before-observer");
                return;
            }
            baseline = input.dwTime;
            int ticket = Interlocked.Increment(ref _deferredGeneration);
            _deferredLastReleaseTime = 0;
            _deferredPending = true;
            InstallMouseHook();
            if (_mouseHook == IntPtr.Zero)
            {
                CancelDeferredActivation();
                HealthLog("activation-deferred rejected=mouse-hook");
                return;
            }
            // Close the gap between reading the input marker and installing
            // the observer. Never defer over an already observed new action.
            if (_handoffInterveningInput || !DeferredInputUnchanged(baseline))
            {
                CancelDeferredActivation();
                HealthLog("activation-deferred rejected=input-before-observer");
                return;
            }
            uint targetPid, targetTid, sourcePid, sourceTid;
            long targetStart, sourceStart;
            if (!DeferredIdentity(target, out targetPid, out targetTid, out targetStart)
                || !DeferredIdentity(source, out sourcePid, out sourceTid, out sourceStart))
            {
                CancelDeferredActivation();
                HealthLog("activation-deferred rejected=identity");
                return;
            }
            MsgForm sink = _msg;
            HealthLog("activation-deferred queued ticket=" + ticket);
            try
            {
              bool queued = ThreadPool.QueueUserWorkItem(delegate
              {
                bool ready = false;
                try
                {
                    var wait = Stopwatch.StartNew();
                    while (wait.ElapsedMilliseconds < 10000
                        && Interlocked.CompareExchange(ref _deferredGeneration, 0, 0) == ticket)
                    {
                        uint pid;
                        if (!NativeMethods.IsWindow(target)
                            || NativeMethods.GetWindowThreadProcessId(target, out pid) != targetTid || pid != targetPid)
                            break;
                        if (WaitForForegroundNotification(target, 50)) { ready = true; break; }
                        Thread.Sleep(100);
                    }
                }
                catch (Exception) { }
                try
                {
                    sink.BeginInvoke((MethodInvoker)delegate
                    {
                        if (!_deferredPending || Interlocked.CompareExchange(ref _deferredGeneration, 0, 0) != ticket)
                        {
                            try { HealthLog("activation-deferred cancelled reason=generation-or-pending ticket=" + ticket); } catch (Exception) { }
                            return;
                        }
                        if (!ready || _session || _committing || !_enabled || _exitRequested
                            // Normalized: the panel claim and hide can hand the
                            // foreground back as a different handle for the same
                            // window (UWP frames vs their CoreWindow), which used
                            // to cancel a perfectly valid deferred hand-over.
                            || NormalizeForeground(NativeMethods.GetForegroundWindow()) != NormalizeForeground(source)
                            || !DeferredInputUnchanged(baseline)
                            || !DeferredIdentityMatches(source, sourcePid, sourceTid, sourceStart)
                            || !DeferredIdentityMatches(target, targetPid, targetTid, targetStart))
                        {
                            CancelDeferredActivation();
                            try
                            {
                                HealthLog("activation-deferred cancelled reason=not-ready-or-state ticket=" + ticket
                                    + " fg=0x" + NativeMethods.GetForegroundWindow().ToInt64().ToString("X")
                                    + " expected=0x" + source.ToInt64().ToString("X"));
                            }
                            catch (Exception) { }
                            return;
                        }
                        CancelDeferredActivation();
                        var activate = Stopwatch.StartNew();
                        _committing = true;
                        bool completed = false;
                        try
                        {
                            bool ok = ForceForeground(target);
                            if (ok)
                            {
                                RememberActivation(_lastResolvedSource != IntPtr.Zero ? _lastResolvedSource : source,
                                    _landedUwpFrame != IntPtr.Zero ? _landedUwpFrame : target);
                                completed = true;
                            }
                            HealthLog("activation-deferred completed ok=" + ok
                                + " foreground=0x" + NativeMethods.GetForegroundWindow().ToInt64().ToString("X")
                                + " elapsed=" + activate.ElapsedMilliseconds + " ticket=" + ticket);
                        }
                        catch (Exception ex) { HealthLog("activation-deferred failed=" + ex.GetType().Name + " ticket=" + ticket); }
                        finally
                        {
                            FinishForegroundHandoff(completed);
                            if (_pendingStart)
                            {
                                _pendingStart = false;
                                PostAt(NativeMethods.WM_APP_START, _pendingReverse ? 1 : 0);
                            }
                        }
                    });
                }
                catch (InvalidOperationException) { }
              });
              if (!queued)
              {
                  CancelDeferredActivation();
                  HealthLog("activation-deferred rejected=worker ticket=" + ticket);
              }
            }
            catch (Exception ex)
            {
                CancelDeferredActivation();
                HealthLog("activation-deferred rejected=" + ex.GetType().Name + " ticket=" + ticket);
            }
        }

        // A system surface (Action Centre, Start, Search) lives in a protected
        // process: its input queue rejects AttachThreadInput with error 5, and
        // the panel stays on top, so the switch can never land while it is up.
        // A synthetic Escape is what actually dismisses it (PostMessage to the
        // surface is ignored). After it closes, the desktop window underneath
        // becomes the source, and joining that queue lets the normal path run.
        // Only called from the source-attach failure branch.
        static bool DismissProtectedSource(ref IntPtr source, ref uint fgThread)
        {
            if (!IsProtectedShellSurface(source)) return false;
            var inputs = new NativeMethods.INPUT[]
            {
                KeyInput(NativeMethods.VK_ESCAPE, false),
                KeyInput(NativeMethods.VK_ESCAPE, true),
            };
            uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs,
                Marshal.SizeOf(typeof(NativeMethods.INPUT)));
            if (sent != inputs.Length)
            {
                // Only part of the sequence landed. The first entry is the
                // Escape-down, so a sent count of one leaves the shell holding
                // a logically pressed Escape: release it on its own.
                if (sent == 1)
                {
                    var release = new NativeMethods.INPUT[] { KeyInput(NativeMethods.VK_ESCAPE, true) };
                    NativeMethods.SendInput(1, release, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
                }
                HealthLog("activation-trace shell dismiss input failed sent=" + sent);
                return false;
            }
            for (int waited = 0; waited < 600; waited += 10)
            {
                System.Threading.Thread.Sleep(10);
                // This runs on the UI thread. A bare Sleep would stall the
                // low-level keyboard/mouse hooks for the whole wait budget, so
                // keep the message pump serviced between polls.
                Application.DoEvents();
                IntPtr now = NativeMethods.GetForegroundWindow();
                if (now != source && !IsProtectedShellSurface(now)) break;
            }
            source = NativeMethods.GetForegroundWindow();
            fgThread = InputQueueThread(source);
            return source != IntPtr.Zero && !IsProtectedShellSurface(source);
        }

        // The queue that owns the foreground lock is the one that receives the
        // user's input, and for a UWP app that is NOT GetForegroundWindow():
        // that handle is the ApplicationFrameWindow, whose thread belongs to
        // ApplicationFrameHost and refuses AttachThreadInput with
        // ERROR_ACCESS_DENIED (measured 2026-11-12 on the Settings window:
        // frame thread -> error 5, hosted CoreWindow thread -> joined). Joining
        // the frame queue was why a switch away from Settings could not be
        // performed at all: the claim never landed and every later step
        // inherited the refusal.
        static uint InputQueueThread(IntPtr foreground)
        {
            IntPtr queue = foreground;
            if (foreground != IntPtr.Zero && ClassNameOf(foreground) == ClassAppFrame)
            {
                IntPtr core = UwpCoreWindowOf(foreground);
                if (core != IntPtr.Zero && NativeMethods.IsWindow(core)) queue = core;
            }
            return queue == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(queue, IntPtr.Zero);
        }

        static bool IsProtectedShellSurface(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (ClassNameOf(hwnd) != ClassCoreWindow) return false;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return false;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName;
                    return string.Equals(name, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "SearchHost", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        static bool _shellActivationRequested;
        static string _shellWakeAppId;
        static IntPtr _landedUwpFrame;

        static bool TryRequestUwpActivation(IntPtr target, out string appId)
        {
            appId = UwpAppId(target);
            if (appId == null) return false;
            string requestedId = appId;
            bool ambiguous = false;
            NativeMethods.EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                if (window == target || !NativeMethods.IsWindowVisible(window)) return true;
                if (ClassNameOf(window) != ClassAppFrame || IsCloaked(window) || !OnCurrentDesktop(window, true)) return true;
                if (!String.Equals(requestedId, UwpAppId(window), StringComparison.OrdinalIgnoreCase)) return true;
                ambiguous = true;
                return false;
            }, IntPtr.Zero);
            if (ambiguous) return false;

            NativeMethods.IApplicationActivationManager manager = null;
            try
            {
                manager = (NativeMethods.IApplicationActivationManager)new NativeMethods.ApplicationActivationManagerClass();
                uint pid;
                int result = manager.ActivateApplication(appId, null, 0, out pid);
                HealthLog("activation-trace shell wake hr=0x" + result.ToString("X8"));
                return result >= 0;
            }
            catch (COMException ex)
            {
                HealthLog("activation-trace shell wake failed hr=0x" + ex.ErrorCode.ToString("X8"));
                return false;
            }
            catch (Exception ex)
            {
                HealthLog("activation-trace shell wake failed ex=" + ex.GetType().Name);
                return false;
            }
            finally
            {
                if (manager != null) try { Marshal.ReleaseComObject(manager); } catch { }
            }
        }

        static bool UwpForegroundLanded(IntPtr target, string appId, out IntPtr landedFrame)
        {
            if (ForegroundIs(target)) { landedFrame = target; return true; }
            IntPtr now = NativeMethods.GetForegroundWindow();
            if (now != IntPtr.Zero && !IsOwnWindow(now))
            {
                IntPtr frame = NormalizeForeground(now);
                if (frame != IntPtr.Zero && String.Equals(appId, UwpAppId(frame), StringComparison.OrdinalIgnoreCase))
                {
                    landedFrame = frame;
                    return true;
                }
            }
            landedFrame = IntPtr.Zero;
            return false;
        }

        static bool TryWakeUwp(IntPtr target)
        {
            string appId;
            if (!TryRequestUwpActivation(target, out appId)) return false;

            // A shell launch can finish after ActivateApplication returns and
            // may replace a suspended frame handle while doing so. Wait briefly
            // and accept either the original handle or a recycled frame for
            // the same AUMID.
            _shellActivationRequested = true;
            _shellWakeAppId = appId;
            _lastFocusPath = "uwp-shell";
            const uint QS_ALLINPUT = 0x04FF;
            const uint MWMO_INPUTAVAILABLE = 4;
            var wait = Stopwatch.StartNew();
            do
            {
                IntPtr landed;
                if (UwpForegroundLanded(target, appId, out landed))
                {
                    _landedUwpFrame = landed;
                    return true;
                }

                long remaining = 600 - wait.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    if (UwpForegroundLanded(target, appId, out landed)) { _landedUwpFrame = landed; return true; }
                    return false;
                }
                uint result = NativeMethods.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, (uint)remaining,
                    QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                if (result != 0)
                {
                    if (UwpForegroundLanded(target, appId, out landed)) { _landedUwpFrame = landed; return true; }
                    return false;
                }
                Application.DoEvents();
            } while (true);
        }

        static void SyncInputSource(IntPtr source)
        {
            if (source == IntPtr.Zero) return;
            IntPtr inputSource = source;
            if (ClassNameOf(source) == ClassAppFrame)
            {
                IntPtr core = UwpCoreWindowOf(source);
                if (core != IntPtr.Zero) inputSource = core;
            }
            WaitForForegroundNotification(inputSource, 50);
        }

        static bool ForceForeground(IntPtr hwnd)
        {
            // Cleared up front so an early return cannot report the previous
            // switch's activation focus as if it belonged to this one.
            _lastActivationDeferred = false;
            _shellActivationRequested = false;
            _shellWakeAppId = null;
            _landedUwpFrame = IntPtr.Zero;
            _lastActivationFocus = IntPtr.Zero;
            _lastPostFocus = "?";
            _skippedFrameFocus = false;
            _lastResolvedSource = IntPtr.Zero;
            _lastFocusPath = "?";
            if (!NativeMethods.IsWindow(hwnd)) return false;
            if (ForegroundIs(hwnd)) return true;
            var sw = Stopwatch.StartNew();

            if (NativeMethods.IsIconic(hwnd))
            {
                NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
                // SW_RESTORE is asynchronous; activating while the window is
                // still minimized is refused. Bounded so a target that never
                // restores cannot stall the commit.
                for (int waited = 0; waited < 250 && NativeMethods.IsIconic(hwnd); waited += 10)
                {
                    System.Threading.Thread.Sleep(10);
                    Application.DoEvents();
                }
                Log("  activation restore waited=" + sw.ElapsedMilliseconds + "ms iconic=" + NativeMethods.IsIconic(hwnd));
            }

            IntPtr source = NativeMethods.GetForegroundWindow();
            uint fgThread = InputQueueThread(source);
            uint myThread = NativeMethods.GetCurrentThreadId();
            uint targetThread = NativeMethods.GetWindowThreadProcessId(hwnd, IntPtr.Zero);
            IntPtr focus = hwnd;
            bool isUwpFrame = ClassNameOf(hwnd) == ClassAppFrame;
            bool wakeAttempted = false;
            if (isUwpFrame && IsCloaked(hwnd))
            {
                wakeAttempted = true;
                if (TryWakeUwp(hwnd)) return true;
                if (_shellActivationRequested && (!NativeMethods.IsWindow(hwnd) || IsCloaked(hwnd))) return false;
            }
            if (NativeMethods.IsHungAppWindow(hwnd) && targetThread != 0 && NativeMethods.IsWindow(hwnd))
            {
                if (isUwpFrame && !wakeAttempted)
                {
                    wakeAttempted = true;
                    if (TryWakeUwp(hwnd)) return true;
                    if (_shellActivationRequested) return false;
                }
                _lastActivationDeferred = true;
                _lastFocusPath = "deferred-unresponsive";
                return false;
            }
            _lastActivationFocus = focus;
            bool joined = fgThread != 0 && fgThread != myThread;
            if (joined && !NativeMethods.AttachThreadInput(myThread, fgThread, true))
            {
                joined = false;
                int attachError = Marshal.GetLastWin32Error();
                HealthLog("activation-trace source attach failed error=" + attachError);
                Log("  activation attach failed err=" + attachError);
                if (attachError == 5 && DismissProtectedSource(ref source, ref fgThread))
                {
                    _lastResolvedSource = source;
                    joined = fgThread != 0 && fgThread != myThread
                        && NativeMethods.AttachThreadInput(myThread, fgThread, true);
                    HealthLog("activation-trace shell source dismissed"
                        + " source=0x" + source.ToInt64().ToString("X")
                        + " joined=" + joined);
                }
            }
            try
            {
                _skippedFrameFocus = true;
                _lastFocusPath = "skip-frame";
                NativeMethods.BringWindowToTop(hwnd);
                bool requested = NativeMethods.SetForegroundWindow(hwnd);
                HealthLog("activation-trace first request=" + requested + " sourceJoined=" + joined
                    + " queue=0x" + fgThread.ToString("X"));
            }
            finally
            {
                if (joined) NativeMethods.AttachThreadInput(myThread, fgThread, false);
            }

            if (ForegroundIs(hwnd))
            {
                _lastPostFocus = "not-read";
                Log("  force-fg 0x" + hwnd.ToInt64().ToString("X") + " ok after " + sw.ElapsedMilliseconds + "ms"
                    + " postFocus=" + _lastPostFocus);
                return true;
            }

            if (!WaitForForegroundNotification(hwnd, 50) && targetThread != 0 && NativeMethods.IsWindow(hwnd))
            {
                if (isUwpFrame && !wakeAttempted)
                {
                    wakeAttempted = true;
                    if (TryWakeUwp(hwnd)) return true;
                    if (_shellActivationRequested) return false;
                }
                _lastActivationDeferred = true;
                _lastFocusPath = "deferred-unresponsive";
                return false;
            }

            // Fallback that used to run on every switch. Reached only when the
            // shell-like attempt was not enough, and logged so a fallback can
            // never be mistaken for the primary path working.
            // The target side obeys the same queue rule as the source side: a
            // UWP frame's own thread refuses the join with ERROR_ACCESS_DENIED
            // (measured: Settings/Store frames), while the hosted CoreWindow's
            // thread accepts it. Resolving it here keeps a UWP target on the
            // deterministic path instead of falling through to the injected
            // input claim.
            uint targetQueue = targetThread != 0 ? InputQueueThread(hwnd) : 0;
            if (!ForegroundIs(hwnd) && targetQueue != 0 && targetQueue != myThread)
            {
                bool targetJoined = NativeMethods.AttachThreadInput(myThread, targetQueue, true);
                if (!targetJoined)
                {
                    HealthLog("activation-trace target attach failed error=" + Marshal.GetLastWin32Error());
                    Log("  activation target attach failed err=" + Marshal.GetLastWin32Error());
                }
                _lastFocusPath = "target-attach-retry";
                Log("  switch refused without joining the target queue; retrying joined");
                try
                {
                    NativeMethods.BringWindowToTop(hwnd);
                    NativeMethods.SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (targetJoined) NativeMethods.AttachThreadInput(myThread, targetQueue, false);
                }
            }

            if (!ForegroundIs(hwnd) && sw.ElapsedMilliseconds < 200)
            {
                uint remaining = (uint)Math.Max(1L, 200L - sw.ElapsedMilliseconds);
                WaitForForegroundNotification(hwnd, remaining);
            }
            Application.DoEvents();

            // The skip above is an optimisation for the common case, not a
            // policy: if the hand-over did not take, retry once with the legacy
            // behaviour so the switch still happens. Logged so a fallback can
            // never be mistaken for the new path working.
            if (!ForegroundIs(hwnd) && _skippedFrameFocus)
            {
                _skippedFrameFocus = false;
                _lastFocusPath = "retry-frame";
                // SetFocus cannot move focus here: both attach/detach pairs have
                // already returned, so no queue is joined. The retry that matters
                // is BringWindowToTop + SetForegroundWindow; the log says so.
                Log("  force-fg retry after a refused hand-over (frame focus unavailable; retrying SFW)");
                NativeMethods.SetFocus(focus);
                NativeMethods.BringWindowToTop(hwnd);
                NativeMethods.SetForegroundWindow(hwnd);
                if (!ForegroundIs(hwnd) && sw.ElapsedMilliseconds < 400)
                {
                    uint remaining = (uint)Math.Max(1L, 400L - sw.ElapsedMilliseconds);
                    WaitForForegroundNotification(hwnd, remaining);
                }
                Application.DoEvents();
            }

            if (isUwpFrame && !wakeAttempted && !ForegroundIs(hwnd))
            {
                wakeAttempted = true;
                if (TryWakeUwp(hwnd)) return true;
                if (!NativeMethods.IsWindow(hwnd) || IsCloaked(hwnd)) return false;
            }

            // The last lever, and the one v1.1.1 relied on: a UWP foreground
            // can leave nothing joinable, and then only the "last input
            // process" route remains. One injected F24 makes this process that
            // owner, after which the same request is granted. Skipped entirely
            // on the normal path - it runs only after two refusals.
            if (!ForegroundIs(hwnd))
            {
                bool staked = StakeInputClaim();
                _lastFocusPath = "stake-input";
                HealthLog("activation-trace stake input sent=" + staked);
                Log("  force-fg claiming the input lock after a refused hand-over");
                if (staked)
                {
                    NativeMethods.BringWindowToTop(hwnd);
                    NativeMethods.SetForegroundWindow(hwnd);
                    if (!ForegroundIs(hwnd) && sw.ElapsedMilliseconds < 500)
                    {
                        uint remaining = (uint)Math.Max(1L, 500L - sw.ElapsedMilliseconds);
                        WaitForForegroundNotification(hwnd, remaining);
                    }
                    Application.DoEvents();
                }
            }
            if (ForegroundIs(hwnd))
            {
                _lastPostFocus = "not-read";
                Log("  force-fg 0x" + hwnd.ToInt64().ToString("X") + " ok after " + sw.ElapsedMilliseconds + "ms"
                    + " postFocus=" + _lastPostFocus);
                return true;
            }
            IntPtr stuck = NativeMethods.GetForegroundWindow();
            Log("  force-fg 0x" + hwnd.ToInt64().ToString("X") + " FAILED, fg stuck at 0x"
                + stuck.ToInt64().ToString("X") + " [" + ClassNameOf(stuck) + "] \""
                + LogText(GetWindowTitle(stuck)) + "\" after " + sw.ElapsedMilliseconds + "ms");
            return false;
        }

        // Post-activation evidence. Answers the one question that matters for
        // the IME symptom: after the hand-over, is the target's own focused
        // window a real control (typing continues), or the top-level frame
        // (focus was left on the frame, which is what ends a composition)?
        // GetGUIThreadInfo has no timeout: against a busy target thread it
        // blocks for as long as that thread takes to pump, and both of its old
        // call sites sat on the UI thread, where that also stalls the low-level
        // hooks. It is gone: the bounded WM_NULL probe in
        // WaitForForegroundNotification is the only target question left, and
        // the focus verdict it used to feed is reported as "not-read".
        static bool WaitForForegroundNotification(IntPtr hwnd, uint timeoutMs)
        {
            IntPtr unused;
            return NativeMethods.SendMessageTimeoutW(hwnd, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero,
                NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_ERRORONEXIT, timeoutMs, out unused) != IntPtr.Zero;
        }

        // ================= chrome rendering (UpdateLayeredWindow, Hopper-style) =================
        static bool EnsureChromeSurface(int w, int h, IntPtr screenDc)
        {
            if (_chromeDib != IntPtr.Zero && _chromeW == w && _chromeH == h
                && _chromeBmp != null && _chromeG != null && _chromeMemDc != IntPtr.Zero)
                return true;
            DisposeChromeSlot(_activeChrome);
            var bmi = new NativeMethods.BITMAPINFOHEADER();
            bmi.biSize = Marshal.SizeOf(typeof(NativeMethods.BITMAPINFOHEADER));
            bmi.biWidth = w; bmi.biHeight = -h; bmi.biPlanes = 1; bmi.biBitCount = 32; bmi.biCompression = 0;
            IntPtr bits;
            _chromeDib = NativeMethods.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            _chromeBits = bits;
            if (_chromeDib == IntPtr.Zero || _chromeBits == IntPtr.Zero) { DisposeChromeSlot(_activeChrome); return false; }
            _chromeMemDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (_chromeMemDc == IntPtr.Zero) { DisposeChromeSlot(_activeChrome); return false; }
            _chromeOldObj = NativeMethods.SelectObject(_chromeMemDc, _chromeDib);
            try
            {
                _chromeBmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _chromeBits);
                // Match 96-DPI coordinates so DrawImage with cached templates/icons stays 1:1 on high-DPI monitors.
                _chromeBmp.SetResolution(96f, 96f);
                _chromeG = Graphics.FromImage(_chromeBmp);
                _chromeG.SmoothingMode = SmoothingMode.AntiAlias;
                _chromeG.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                _chromeW = w;
                _chromeH = h;
                return true;
            }
            catch
            {
                DisposeChromeSlot(_activeChrome);
                return false;
            }
        }

        static void DisposeChromeSlot(ChromeSurfaceSlot slot)
        {
            if (slot == null) return;
            if (slot.G != null) { slot.G.Dispose(); slot.G = null; }
            if (slot.Bmp != null) { slot.Bmp.Dispose(); slot.Bmp = null; }
            if (slot.MemDc != IntPtr.Zero)
            {
                if (slot.OldObj != IntPtr.Zero)
                {
                    NativeMethods.SelectObject(slot.MemDc, slot.OldObj);
                    slot.OldObj = IntPtr.Zero;
                }
                NativeMethods.DeleteDC(slot.MemDc);
                slot.MemDc = IntPtr.Zero;
            }
            if (slot.Dib != IntPtr.Zero) { NativeMethods.DeleteObject(slot.Dib); slot.Dib = IntPtr.Zero; }
            if (slot.RingBackup != IntPtr.Zero) { Marshal.FreeHGlobal(slot.RingBackup); slot.RingBackup = IntPtr.Zero; }
            slot.RingBackupCap = 0;
            slot.RingBackupRect = new NativeMethods.RECT();
            slot.Bits = IntPtr.Zero;
            slot.W = 0; slot.H = 0;
            slot.PageValid = false;
            slot.Cards.Clear();
            slot.DrawnIndex = -1;
            slot.LastUsedSeq = 0;
            if (_submittedChromeSlot == slot)
            {
                _submittedChromeSlot = null;
                _chromeSubmittedOnce = false;
            }
        }

        static void DisposeChromeSurface()
        {
            foreach (var slot in _chromeSlots) DisposeChromeSlot(slot);
            _activeChrome = _chromeSlots[0];
            _submittedChromeSlot = null;
            _chromeSubmittedOnce = false;
        }

        static void SelectChromeSlot(int w, int h)
        {
            for (int i = 0; i < _chromeSlots.Length; i++)
            {
                if (ChromeGeometryMatches(_chromeSlots[i], w, h))
                {
                    _activeChrome = _chromeSlots[i];
                    _activeChrome.LastUsedSeq = ++_chromeSlotSeq;
                    return;
                }
            }
            ChromeSurfaceSlot chosen = null;
            for (int i = 0; i < _chromeSlots.Length; i++)
            {
                if (_chromeSlots[i].Dib == IntPtr.Zero) { chosen = _chromeSlots[i]; break; }
            }
            if (chosen == null)
            {
                for (int i = 0; i < _chromeSlots.Length; i++)
                {
                    if (_chromeSlots[i].Dib != IntPtr.Zero && _chromeSlots[i].W == w && _chromeSlots[i].H == h)
                    { chosen = _chromeSlots[i]; break; }
                }
            }
            if (chosen == null)
            {
                chosen = _chromeSlots[0].LastUsedSeq <= _chromeSlots[1].LastUsedSeq ? _chromeSlots[0] : _chromeSlots[1];
            }
            _activeChrome = chosen;
            _activeChrome.LastUsedSeq = ++_chromeSlotSeq;
        }

        static void DisposeRenderCache()
        {
            if (_headerFont != null) { _headerFont.Dispose(); _headerFont = null; }
            _cachedFontPx = 0;
            if (_headerBrush != null) { _headerBrush.Dispose(); _headerBrush = null; }
            _cachedHeaderColor = Color.Empty;
            if (_panelStrokePen != null) { _panelStrokePen.Dispose(); _panelStrokePen = null; }
            _cachedPanelStrokeColor = Color.Empty; _cachedPanelStrokeW = 0;
            if (_focusShadowPen != null) { _focusShadowPen.Dispose(); _focusShadowPen = null; }
            _cachedFocusShadowColor = Color.Empty; _cachedFocusShadowW = 0;
            if (_focusAccentPen != null) { _focusAccentPen.Dispose(); _focusAccentPen = null; }
            _cachedFocusAccentColor = Color.Empty; _cachedFocusAccentW = 0;
            if (_panelPath != null) { _panelPath.Dispose(); _panelPath = null; }
            _cachedPanelPathW = 0; _cachedPanelPathH = 0; _cachedPanelPathR = 0;
            if (_cardSolidTemplate != null) { _cardSolidTemplate.Dispose(); _cardSolidTemplate = null; }
            if (_cardThumbTemplate != null) { _cardThumbTemplate.Dispose(); _cardThumbTemplate = null; }
            _tplTileW = 0; _tplTileH = 0; _tplHeaderH = 0; _tplRadius = 0; _tplPvInset = 0; _tplStrokeW = 0; _tplPad = 0;
            ClearIconBitmapCache();
            ClearHeaderBitmapCache();
            _iconBitmapSize = 0;
        }

        static void EnsureRenderResources(double scale, bool light, Color accent)
        {
            int fontPx = Math.Max(1, Logic.Scaled(scale, 14));
            if (_headerFont == null || _cachedFontPx != fontPx)
            {
                if (_headerFont != null) _headerFont.Dispose();
                _headerFont = new Font("Segoe UI", fontPx, GraphicsUnit.Pixel);
                _cachedFontPx = fontPx;
            }
            Color hdrColor = HeaderTextC(light);
            if (_headerBrush == null || _cachedHeaderColor.ToArgb() != hdrColor.ToArgb())
            {
                if (_headerBrush != null) _headerBrush.Dispose();
                _headerBrush = new SolidBrush(hdrColor);
                _cachedHeaderColor = hdrColor;
            }
            int strokeW = Math.Max(1, Logic.Scaled(scale, 1));
            Color panelStroke = PanelStrokeC(light);
            if (_panelStrokePen == null || _cachedPanelStrokeW != strokeW || _cachedPanelStrokeColor.ToArgb() != panelStroke.ToArgb())
            {
                if (_panelStrokePen != null) _panelStrokePen.Dispose();
                _panelStrokePen = new Pen(panelStroke, strokeW);
                _cachedPanelStrokeW = strokeW;
                _cachedPanelStrokeColor = panelStroke;
            }
            Color focusShadow = FocusShadowC(light);
            if (_focusShadowPen == null || _cachedFocusShadowW != strokeW || _cachedFocusShadowColor.ToArgb() != focusShadow.ToArgb())
            {
                if (_focusShadowPen != null) _focusShadowPen.Dispose();
                _focusShadowPen = new Pen(focusShadow, strokeW);
                _cachedFocusShadowW = strokeW;
                _cachedFocusShadowColor = focusShadow;
            }
            int ringW = Math.Max(2, Logic.Scaled(scale, 4));
            if (_focusAccentPen == null || _cachedFocusAccentW != ringW || _cachedFocusAccentColor.ToArgb() != accent.ToArgb())
            {
                if (_focusAccentPen != null) _focusAccentPen.Dispose();
                _focusAccentPen = new Pen(accent, ringW);
                _cachedFocusAccentW = ringW;
                _cachedFocusAccentColor = accent;
            }
        }

        static void EnsurePanelPath(int w, int h, int radius)
        {
            if (_panelPath != null && _cachedPanelPathW == w && _cachedPanelPathH == h && _cachedPanelPathR == radius)
                return;
            if (_panelPath != null) _panelPath.Dispose();
            _panelPath = RoundRect(0, 0, w, h, radius);
            _cachedPanelPathW = w;
            _cachedPanelPathH = h;
            _cachedPanelPathR = radius;
        }

        static Bitmap BuildCardTemplate(int tileW, int tileH, int headerH, int radius, int pvInset, int strokeW, int pad, bool light, bool withHole)
        {
            var bmp = new Bitmap(tileW + 2 * pad, tileH + 2 * pad, PixelFormat.Format32bppPArgb);
            bmp.SetResolution(96f, 96f);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var cardPath = RoundRect(pad, pad, pad + tileW, pad + tileH, radius))
                using (var b = new SolidBrush(CardColor(light)))
                using (var p = new Pen(CardStrokeC(light), strokeW))
                {
                    g.FillPath(b, cardPath);
                    g.DrawPath(p, cardPath);
                    int pw = tileW - 2 * pvInset;
                    int ph = tileH - pvInset - headerH;
                    if (pw > 0 && ph > 0)
                    {
                        using (var back = new SolidBrush(CardSolid(light)))
                        {
                            g.SetClip(cardPath);
                            g.FillRectangle(back, pad + pvInset, pad + headerH, pw, ph);
                            g.ResetClip();
                        }
                        if (withHole)
                        {
                            var pvF = new RectangleF(pad + pvInset, pad + headerH, pw, ph);
                            using (var hole = BottomRoundRect(pvF, radius))
                            using (var tr = new SolidBrush(Color.FromArgb(0, 0, 0, 0)))
                            {
                                g.CompositingMode = CompositingMode.SourceCopy;
                                g.FillPath(tr, hole);
                                g.CompositingMode = CompositingMode.SourceOver;
                            }
                        }
                    }
                }
            }
            return bmp;
        }

        static void EnsureCardTemplates(ref Logic.OverlayLayout layout, bool light)
        {
            if (layout.tileW <= 0 || layout.tileH <= 0) return;
            int pvInset = Logic.Scaled(layout.scale, 1);
            int strokeW = Math.Max(1, pvInset);
            if (_cardSolidTemplate != null && _cardThumbTemplate != null
                && _tplTileW == layout.tileW && _tplTileH == layout.tileH
                && _tplHeaderH == layout.headerH && _tplRadius == layout.radius
                && _tplPvInset == pvInset && _tplStrokeW == strokeW && _tplLight == light)
                return;
            if (_cardSolidTemplate != null) { _cardSolidTemplate.Dispose(); _cardSolidTemplate = null; }
            if (_cardThumbTemplate != null) { _cardThumbTemplate.Dispose(); _cardThumbTemplate = null; }
            int pad = strokeW + 1;
            _cardSolidTemplate = BuildCardTemplate(layout.tileW, layout.tileH, layout.headerH, layout.radius, pvInset, strokeW, pad, light, false);
            _cardThumbTemplate = BuildCardTemplate(layout.tileW, layout.tileH, layout.headerH, layout.radius, pvInset, strokeW, pad, light, true);
            _tplTileW = layout.tileW;
            _tplTileH = layout.tileH;
            _tplHeaderH = layout.headerH;
            _tplRadius = layout.radius;
            _tplPvInset = pvInset;
            _tplStrokeW = strokeW;
            _tplPad = pad;
            _tplLight = light;
        }

        static NativeMethods.RECT FocusRingBounds(NativeMethods.RECT tile, double scale, int panelW, int panelH)
        {
            int gPad = Logic.Scaled(scale, 6), gOut = gPad + Logic.Scaled(scale, 2);
            int ringW = Math.Max(2, Logic.Scaled(scale, 4));
            int margin = gOut + (ringW + 1) / 2 + 3;
            return new NativeMethods.RECT
            {
                Left = Math.Max(0, tile.Left - margin),
                Top = Math.Max(0, tile.Top - margin),
                Right = Math.Min(panelW, tile.Right + margin),
                Bottom = Math.Min(panelH, tile.Bottom + margin)
            };
        }

        static void SaveRingPatch(NativeMethods.RECT rc)
        {
            int rw = rc.Right - rc.Left, rh = rc.Bottom - rc.Top;
            if (rw <= 0 || rh <= 0 || _chromeBits == IntPtr.Zero || _chromeW <= 0) return;
            long needed = (long)rw * rh * 4;
            if (_ringBackup == IntPtr.Zero || _ringBackupCap < needed)
            {
                if (_ringBackup != IntPtr.Zero) Marshal.FreeHGlobal(_ringBackup);
                _ringBackup = Marshal.AllocHGlobal((IntPtr)needed);
                _ringBackupCap = needed;
            }
            long stride = (long)_chromeW * 4;
            int rowBytes = rw * 4;
            long bitsBase = _chromeBits.ToInt64();
            long bufBase = _ringBackup.ToInt64();
            for (int y = 0; y < rh; y++)
                NativeMethods.CopyMemory(new IntPtr(bufBase + (long)y * rowBytes),
                    new IntPtr(bitsBase + (long)(rc.Top + y) * stride + (long)rc.Left * 4), (UIntPtr)(uint)rowBytes);
        }

        static void RestoreRingPatch(NativeMethods.RECT rc)
        {
            int rw = rc.Right - rc.Left, rh = rc.Bottom - rc.Top;
            if (rw <= 0 || rh <= 0 || _chromeBits == IntPtr.Zero || _ringBackup == IntPtr.Zero || _chromeW <= 0) return;
            if ((long)rw * rh * 4 > _ringBackupCap) return;
            long stride = (long)_chromeW * 4;
            int rowBytes = rw * 4;
            long bitsBase = _chromeBits.ToInt64();
            long bufBase = _ringBackup.ToInt64();
            for (int y = 0; y < rh; y++)
                NativeMethods.CopyMemory(new IntPtr(bitsBase + (long)(rc.Top + y) * stride + (long)rc.Left * 4),
                    new IntPtr(bufBase + (long)y * rowBytes), (UIntPtr)(uint)rowBytes);
        }

        static void DrawFocusRing(Graphics g, NativeMethods.RECT tile, double scale)
        {
            int gPad = Logic.Scaled(scale, 6), gOut = gPad + Logic.Scaled(scale, 2);
            int outerR = Logic.Scaled(scale, 18), innerR = outerR - Logic.Scaled(scale, 2);
            using (var ringIn = RoundRect(tile.Left - gPad, tile.Top - gPad, tile.Right + gPad, tile.Bottom + gPad, innerR))
            using (var ringOut = RoundRect(tile.Left - gOut, tile.Top - gOut, tile.Right + gOut, tile.Bottom + gOut, outerR))
            {
                g.DrawPath(_focusShadowPen, ringIn);
                g.DrawPath(_focusAccentPen, ringOut);
            }
        }

        static void WarmupOverlay()
        {
            try
            {
                if (_exitRequested || _session || _committing) return;
                IntPtr refHwnd = NativeMethods.GetForegroundWindow();
                if (refHwnd == IntPtr.Zero && _msg != null && _msg.IsHandleCreated) refHwnd = _msg.Handle;
                NativeMethods.RECT work;
                double scale = MonitorScale(refHwnd, out work);
                bool light = LightTheme();
                Color accent = AccentColor();
                var layout = new Logic.OverlayLayout();
                Logic.ComputeLayout(work, 12, scale, ref layout);
                if (layout.scale > 0 && layout.tileW > 0 && layout.tileH > 0)
                {
                    EnsureCardTemplates(ref layout, light);
                    EnsureRenderResources(layout.scale, light, accent);
                    IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
                    IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero, bits = IntPtr.Zero;
                    try
                    {
                        if (screenDc != IntPtr.Zero)
                        {
                            var bmi = new NativeMethods.BITMAPINFOHEADER();
                            bmi.biSize = Marshal.SizeOf(typeof(NativeMethods.BITMAPINFOHEADER));
                            bmi.biWidth = 32; bmi.biHeight = -32; bmi.biPlanes = 1; bmi.biBitCount = 32; bmi.biCompression = 0;
                            dib = NativeMethods.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                            if (dib != IntPtr.Zero && bits != IntPtr.Zero)
                            {
                                memDc = NativeMethods.CreateCompatibleDC(screenDc);
                                if (memDc != IntPtr.Zero) old = NativeMethods.SelectObject(memDc, dib);
                                using (var tmp = new Bitmap(32, 32, 32 * 4, PixelFormat.Format32bppPArgb, bits))
                                {
                                    tmp.SetResolution(96f, 96f);
                                    using (var g = Graphics.FromImage(tmp))
                                    {
                                        g.SmoothingMode = SmoothingMode.AntiAlias;
                                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                                        g.DrawString("A", _headerFont, _headerBrush, new RectangleF(0, 0, 32, 32), _headerFormat);
                                        DrawFocusRing(g, new NativeMethods.RECT { Left = 8, Top = 8, Right = 24, Bottom = 24 }, layout.scale);
                                        g.Flush(FlushIntention.Sync);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (memDc != IntPtr.Zero)
                        {
                            if (old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
                            NativeMethods.DeleteDC(memDc);
                        }
                        if (dib != IntPtr.Zero) NativeMethods.DeleteObject(dib);
                        if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
                    }
                    if (_iconBitmapSize == 0 && layout.iconSize > 0) _iconBitmapSize = layout.iconSize;
                }
                var entries = EnumerateEntries(IntPtr.Zero, null);
                foreach (var e in entries) CachedIcon(e.Exe, e.ReprHwnd);
            }
            catch { }
        }

        static void RenderChrome() { RenderChrome(true, true); }

        static string CardTitle(AppEntry app)
        {
            return string.IsNullOrEmpty(app.Title) ? Path.GetFileName(app.Exe) : app.Title;
        }

        static int ChromeTotalPages()
        {
            int size = Math.Max(1, _layout.pageSize);
            return (_apps.Count + size - 1) / size;
        }

        // Geometry, theme and page identity of the painted surface, independent
        // of card content. When this holds, the previous surface is reusable
        // and only the cards whose content changed need repainting.
        static bool ChromeGeometryMatches(ChromeSurfaceSlot slot, int w, int h)
        {
            if (slot == null || !slot.PageValid || slot.W != w || slot.H != h
                || slot.PageScale != _scale || slot.PageLight != _sessionLight || slot.PageAccent != _sessionAccent
                || slot.PageStart != _pageStart || slot.PageSize != _layout.pageSize || slot.PageColumns != _layout.cols
                || slot.TotalPages != ChromeTotalPages()) return false;
            return slot.Cards.Count == Math.Min(_layout.pageSize, _apps.Count - _pageStart);
        }

        static bool ChromeGeometryMatches(int w, int h)
        {
            return ChromeGeometryMatches(_activeChrome, w, h);
        }

        static bool ChromeCardChanged(ChromeSurfaceSlot surface, int slot)
        {
            var card = surface.Cards[slot];
            var app = _apps[_pageStart + slot];
            return card.Title != CardTitle(app) || card.Icon != app.Icon
                || card.HasThumbnail != (app.Thumb != IntPtr.Zero);
        }

        static bool ChromeCardChanged(int slot)
        {
            return ChromeCardChanged(_activeChrome, slot);
        }

        static bool ChromePageMatches()
        {
            for (int s = 0; s < _chromeSlots.Length; s++)
            {
                var surface = _chromeSlots[s];
                if (!ChromeGeometryMatches(surface, _layout.panelW, _layout.panelH)) continue;
                bool allMatch = true;
                for (int slot = 0; slot < surface.Cards.Count; slot++)
                {
                    if (ChromeCardChanged(surface, slot)) { allMatch = false; break; }
                }
                if (allMatch) return true;
            }
            return false;
        }

        // Same stampability rule as DrawCardsBase. Every card footprint is
        // written with SourceCopy there, which is what lets a single card be
        // restamped over the existing surface and still match a full paint
        // byte for byte.
        static bool ChromeCardsStampable(int w, int h)
        {
            if (_cardSolidTemplate == null || _cardThumbTemplate == null) return false;
            if (_tplTileW != _layout.tileW || _tplTileH != _layout.tileH || _layout.gap < 2 * _tplPad) return false;
            int strokeW = Math.Max(1, Logic.Scaled(_scale, 1));
            int pageEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
            for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
            {
                NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                if (tile.Left - _tplPad <= strokeW || tile.Top - _tplPad <= strokeW
                    || tile.Right + _tplPad >= w - strokeW || tile.Bottom + _tplPad >= h - strokeW) return false;
            }
            return true;
        }

        static void UnionDirty(ref NativeMethods.RECT acc, ref bool has, NativeMethods.RECT r)
        {
            if (r.Right <= r.Left || r.Bottom <= r.Top) return;
            if (!has) { acc = r; has = true; return; }
            acc.Left = Math.Min(acc.Left, r.Left);
            acc.Top = Math.Min(acc.Top, r.Top);
            acc.Right = Math.Max(acc.Right, r.Right);
            acc.Bottom = Math.Max(acc.Bottom, r.Bottom);
        }

        // Repaint only the cards whose content changed, on the existing DIB.
        // A full paint clears the whole surface and resubmits it; across
        // sessions the geometry almost always matches and only a title, an
        // icon or a thumbnail state differs, so this is the same pixels for a
        // fraction of the work.
        static void RenderChromeDifferential(int w, int h, IntPtr screenDc, bool showWindow)
        {
            EnsureRenderResources(_scale, _sessionLight, _sessionAccent);
            bool hasDirty = false;
            var dirty = new NativeMethods.RECT();
            // Remove the previous focus ring first: its backup holds the
            // pixels from before that ring was drawn.
            if (_chromeDrawnIndex >= 0 && _ringBackupRect.Right > _ringBackupRect.Left && _ringBackupRect.Bottom > _ringBackupRect.Top)
            {
                RestoreRingPatch(_ringBackupRect);
                UnionDirty(ref dirty, ref hasDirty, _ringBackupRect);
            }
            _ringBackupRect = new NativeMethods.RECT();
            _chromeDrawnIndex = -1;

            int pageEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
            // A few pixels of slack cover the antialiased edge of a header
            // drawn outside the tile footprint.
            int margin = _tplPad + 4;
            for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
            {
                if (!ChromeCardChanged(slot)) continue;
                var app = _apps[i];
                NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                Bitmap tpl = app.Thumb != IntPtr.Zero ? _cardThumbTemplate : _cardSolidTemplate;
                _chromeG.CompositingMode = CompositingMode.SourceCopy;
                _chromeG.DrawImage(tpl, tile.Left - _tplPad, tile.Top - _tplPad, tpl.Width, tpl.Height);
                _chromeG.CompositingMode = CompositingMode.SourceOver;
                DrawCardHeader(_chromeG, app, tile);
                UnionDirty(ref dirty, ref hasDirty, new NativeMethods.RECT
                {
                    Left = tile.Left - margin,
                    Top = tile.Top - margin,
                    Right = tile.Right + margin,
                    Bottom = tile.Bottom + margin
                });
            }
            _chromeG.Flush(FlushIntention.Sync);

            if (_index >= _pageStart && _index < pageEnd)
            {
                int slot = _index - _pageStart;
                NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                NativeMethods.RECT ringRect = FocusRingBounds(tile, _scale, w, h);
                SaveRingPatch(ringRect);
                DrawFocusRing(_chromeG, tile, _scale);
                _chromeG.Flush(FlushIntention.Sync);
                _ringBackupRect = ringRect;
                _chromeDrawnIndex = _index;
                UnionDirty(ref dirty, ref hasDirty, ringRect);
            }
            _chromeCards.Clear();
            for (int i = _pageStart; i < pageEnd; i++)
            {
                var app = _apps[i];
                _chromeCards.Add(new ChromeCard { Title = CardTitle(app), Icon = app.Icon, HasThumbnail = app.Thumb != IntPtr.Zero });
            }
            SubmitChrome(w, h, screenDc, showWindow, hasDirty ? (NativeMethods.RECT?)dirty : null);
        }

        static bool ChromeSubmissionMatches(int w, int h)
        {
            return _chromeSubmittedOnce && _chrome != null && _chrome.IsHandleCreated && _chrome.Handle == _chromeSubmittedHwnd
                && _chromeSubmittedX == _layout.panelX && _chromeSubmittedY == _layout.panelY
                && _chromeSubmittedW == w && _chromeSubmittedH == h;
        }

        static void RenderChrome(bool full, bool showWindow)
        {
            int w = _layout.panelW, h = _layout.panelH;
            if (w <= 0 || h <= 0) return;
            if (!full && _chromePageValid && _chromeDrawnIndex == _index && _submittedChromeSlot == _activeChrome
                && ChromeSubmissionMatches(w, h)
                && (!showWindow || NativeMethods.IsWindowVisible(_chrome.Handle))) return;
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            try
            {
                SelectChromeSlot(w, h);
                if (!EnsureChromeSurface(w, h, screenDc)) return;

                if (ChromeGeometryMatches(w, h))
                {
                    if (!full && _chromeDrawnIndex == _index)
                    {
                        if (_submittedChromeSlot != _activeChrome || !ChromeSubmissionMatches(w, h)
                            || (showWindow && !NativeMethods.IsWindowVisible(_chrome.Handle)))
                            SubmitChrome(w, h, screenDc, showWindow, null);
                        return;
                    }
                    EnsureCardTemplates(ref _layout, _sessionLight);
                    if (ChromeCardsStampable(w, h))
                    {
                        RenderChromeDifferential(w, h, screenDc, showWindow);
                        return;
                    }
                }

                if (!full && _chromePageValid && _chromeW == w && _chromeH == h)
                {
                    EnsureRenderResources(_scale, _sessionLight, _sessionAccent);
                    bool hasDirty = false;
                    var dirty = new NativeMethods.RECT();
                    if (_chromeDrawnIndex >= 0 && _ringBackupRect.Right > _ringBackupRect.Left && _ringBackupRect.Bottom > _ringBackupRect.Top)
                    {
                        RestoreRingPatch(_ringBackupRect);
                        dirty = _ringBackupRect;
                        hasDirty = true;
                    }
                    _ringBackupRect = new NativeMethods.RECT();
                    _chromeDrawnIndex = -1;
                    int pageEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
                    if (_index >= _pageStart && _index < pageEnd)
                    {
                        int slot = _index - _pageStart;
                        NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                        NativeMethods.RECT newRect = FocusRingBounds(tile, _scale, w, h);
                        SaveRingPatch(newRect);
                        _chromeG.CompositingMode = CompositingMode.SourceOver;
                        DrawFocusRing(_chromeG, tile, _scale);
                        _chromeG.Flush(FlushIntention.Sync);
                        _ringBackupRect = newRect;
                        _chromeDrawnIndex = _index;
                        if (hasDirty)
                        {
                            dirty.Left = Math.Min(dirty.Left, newRect.Left);
                            dirty.Top = Math.Min(dirty.Top, newRect.Top);
                            dirty.Right = Math.Max(dirty.Right, newRect.Right);
                            dirty.Bottom = Math.Max(dirty.Bottom, newRect.Bottom);
                        }
                        else { dirty = newRect; hasDirty = true; }
                    }
                    SubmitChrome(w, h, screenDc, showWindow, hasDirty ? (NativeMethods.RECT?)dirty : null);
                    return;
                }

                _chromePageValid = false;
                _chromeDrawnIndex = -1;
                _ringBackupRect = new NativeMethods.RECT();
                bool light = _sessionLight;
                Color accent = _sessionAccent;
                // Sub-stage timings of a full paint: a multi-second chrome
                // stage (seen at 9 s in the health log) can only be attributed
                // to resources, clearing, card stamping, ring or submission
                // once each is measured separately.
                var chromeWatch = Stopwatch.StartNew();
                EnsureRenderResources(_scale, light, accent);
                EnsurePanelPath(w, h, Logic.Scaled(_scale, 8));
                EnsureCardTemplates(ref _layout, light);
                long chromeRes = chromeWatch.ElapsedTicks;

                NativeMethods.ZeroMemory(_chromeBits, (UIntPtr)((long)w * h * 4));
                _chromeG.CompositingMode = CompositingMode.SourceOver;
                _chromeG.DrawPath(_panelStrokePen, _panelPath);
                long chromeZero = chromeWatch.ElapsedTicks;
                DrawCardsBase(_chromeG, w, h, light);
                DrawPageIndicator(_chromeG, w, h, light);
                // Required: SaveRingPatch reads the DIB bits directly below.
                _chromeG.Flush(FlushIntention.Sync);
                long chromeCards = chromeWatch.ElapsedTicks;

                int fullEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
                if (_index >= _pageStart && _index < fullEnd)
                {
                    int slot = _index - _pageStart;
                    NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                    NativeMethods.RECT ringRect = FocusRingBounds(tile, _scale, w, h);
                    SaveRingPatch(ringRect);
                    DrawFocusRing(_chromeG, tile, _scale);
                    _chromeG.Flush(FlushIntention.Sync);
                    _ringBackupRect = ringRect;
                    _chromeDrawnIndex = _index;
                }
                _chromeCards.Clear();
                for (int i = _pageStart; i < fullEnd; i++)
                {
                    var app = _apps[i];
                    _chromeCards.Add(new ChromeCard { Title = CardTitle(app), Icon = app.Icon, HasThumbnail = app.Thumb != IntPtr.Zero });
                }
                _chromePageStart = _pageStart;
                _chromePageSize = _layout.pageSize;
                _chromePageColumns = _layout.cols;
                _chromeTotalPages = ChromeTotalPages();
                _chromePageScale = _scale;
                _chromePageLight = light;
                _chromePageAccent = accent;
                _chromePageValid = true;
                SubmitChrome(w, h, screenDc, showWindow, null);
                RecordChromeStages(chromeWatch, chromeRes, chromeZero, chromeCards);
            }
            finally
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Aggregates the full-paint sub-stages across a session so the single
        // "perf start" line can carry them without a log line per repaint.
        static long _chromeResTicks, _chromeZeroTicks, _chromeCardsTicks, _chromeRingTicks;
        static int _chromeFullPaints;

        static void RecordChromeStages(Stopwatch watch, long res, long zero, long cards)
        {
            long now = watch.ElapsedTicks;
            _chromeResTicks += res;
            _chromeZeroTicks += zero - res;
            _chromeCardsTicks += cards - zero;
            // Everything between the card stamp and submission is the focus
            // ring patch (save + draw + flush) plus the page bookkeeping.
            _chromeRingTicks += now - cards;
            _chromeFullPaints++;
        }

        static string ChromeStageSummary()
        {
            if (_chromeFullPaints == 0) return "";
            double ms = 1000.0 / Stopwatch.Frequency;
            string s = " chromePaints=" + _chromeFullPaints
                + " chromeRes=" + (_chromeResTicks * ms).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " chromeZero=" + (_chromeZeroTicks * ms).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " chromeCards=" + (_chromeCardsTicks * ms).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " chromeRingSubmit=" + (_chromeRingTicks * ms).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            _chromeResTicks = _chromeZeroTicks = _chromeCardsTicks = _chromeRingTicks = 0;
            _chromeFullPaints = 0;
            return s;
        }

        static Bitmap GetOrCreateHeaderBitmap(AppEntry app, int hdrW, int hdrH, int textOffset, string title)
        {
            if (hdrW <= 0 || hdrH <= 0) return null;
            var key = new HeaderCacheKey
            {
                Title = title,
                Icon = app.Icon,
                Width = hdrW,
                Height = hdrH,
                IconSize = _layout.iconSize,
                FontPx = _cachedFontPx,
                Light = _sessionLight
            };
            Bitmap cached;
            if (_headerBitmapCache.TryGetValue(key, out cached) && cached != null) return cached;
            while (_headerBitmapCache.Count >= MaxHeaderBitmapCacheEntries && _headerBitmapOrder.Count > 0)
            {
                HeaderCacheKey oldest = _headerBitmapOrder.Dequeue();
                Bitmap oldBmp;
                if (_headerBitmapCache.TryGetValue(oldest, out oldBmp))
                {
                    _headerBitmapCache.Remove(oldest);
                    if (oldBmp != null) oldBmp.Dispose();
                }
            }
            Bitmap bmp = null;
            try
            {
                bmp = new Bitmap(hdrW, hdrH, PixelFormat.Format32bppPArgb);
                bmp.SetResolution(96f, 96f);
                using (var hg = Graphics.FromImage(bmp))
                {
                    hg.SmoothingMode = SmoothingMode.AntiAlias;
                    hg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    if (app.Icon != null)
                    {
                        int iy = (hdrH - _layout.iconSize) / 2;
                        Bitmap iconBmp = GetIconBitmap(app.Icon, _layout.iconSize);
                        if (iconBmp != null) hg.DrawImage(iconBmp, 0, iy, iconBmp.Width, iconBmp.Height);
                        else hg.DrawIcon(app.Icon, new Rectangle(0, iy, _layout.iconSize, _layout.iconSize));
                    }
                    var rect = new RectangleF(textOffset, 0, Math.Max(0, hdrW - textOffset), hdrH);
                    hg.DrawString(title, _headerFont, _headerBrush, rect, _headerFormat);
                }
                _headerBitmapCache[key] = bmp;
                _headerBitmapOrder.Enqueue(key);
                return bmp;
            }
            catch
            {
                if (bmp != null) bmp.Dispose();
                return null;
            }
        }

        static void DrawCardHeader(Graphics g, AppEntry app, NativeMethods.RECT tile)
        {
            NativeMethods.RECT hdr = Logic.HeaderRect(ref _layout, tile);
            int hdrW = hdr.Right - hdr.Left;
            int hdrH = _layout.headerH;
            if (hdrW <= 0 || hdrH <= 0) return;
            int textOffset = app.Icon != null ? _layout.iconSize + Logic.Scaled(_scale, 8) : 0;
            string title = CardTitle(app);
            Bitmap hdrBmp = GetOrCreateHeaderBitmap(app, hdrW, hdrH, textOffset, title);
            if (hdrBmp != null)
            {
                g.DrawImageUnscaled(hdrBmp, hdr.Left, tile.Top);
                return;
            }
            int textLeft = hdr.Left + textOffset;
            if (app.Icon != null)
            {
                int iy = tile.Top + (hdrH - _layout.iconSize) / 2;
                Bitmap iconBmp = GetIconBitmap(app.Icon, _layout.iconSize);
                if (iconBmp != null) g.DrawImage(iconBmp, hdr.Left, iy, iconBmp.Width, iconBmp.Height);
                else g.DrawIcon(app.Icon, new Rectangle(hdr.Left, iy, _layout.iconSize, _layout.iconSize));
            }
            var rect = new RectangleF(textLeft, tile.Top, hdr.Right - textLeft, hdrH);
            g.DrawString(title, _headerFont, _headerBrush, rect, _headerFormat);
        }

        static void DrawCardDirect(Graphics g, AppEntry app, NativeMethods.RECT tile, bool light)
        {
            NativeMethods.RECT pv = Logic.PreviewRect(ref _layout, tile);
            GraphicsPath cardPath = RoundRect(tile.Left, tile.Top, tile.Right, tile.Bottom, _layout.radius);
            GraphicsPath hole = null;
            try
            {
                using (var b = new SolidBrush(CardColor(light))) g.FillPath(b, cardPath);
                using (var p = new Pen(CardStrokeC(light), Math.Max(1, Logic.Scaled(_scale, 1)))) g.DrawPath(p, cardPath);

                int pw = pv.Right - pv.Left, ph = pv.Bottom - pv.Top;
                if (pw > 0 && ph > 0)
                {
                    var pvF = new RectangleF(pv.Left, pv.Top, pw, ph);
                    using (var back = new SolidBrush(CardSolid(light)))
                    {
                        g.SetClip(cardPath);
                        g.FillRectangle(back, pv.Left, pv.Top, pw, ph);
                        g.ResetClip();
                    }
                    if (app.Thumb != IntPtr.Zero)
                    {
                        hole = BottomRoundRect(pvF, _layout.radius);
                        g.CompositingMode = CompositingMode.SourceCopy;
                        using (var tr = new SolidBrush(Color.FromArgb(0, 0, 0, 0)))
                            g.FillPath(tr, hole);
                        g.CompositingMode = CompositingMode.SourceOver;
                        hole.Dispose(); hole = null;
                    }
                }
                DrawCardHeader(g, app, tile);
            }
            finally
            {
                if (hole != null) hole.Dispose();
                cardPath.Dispose();
            }
        }

        // Draws every base card on the current page (without the selection ring,
        // which RenderChrome applies on top via a single-tile backup patch).
        static void DrawCardsBase(Graphics g, int w, int h, bool light)
        {
            int pageEnd = Math.Min(_pageStart + _layout.pageSize, _apps.Count);
            int strokeW = Math.Max(1, Logic.Scaled(_scale, 1));
            bool canStamp = _cardSolidTemplate != null && _cardThumbTemplate != null
                && _tplTileW == _layout.tileW && _tplTileH == _layout.tileH && _layout.gap >= 2 * _tplPad;
            if (canStamp)
            {
                for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
                {
                    NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                    if (tile.Left - _tplPad <= strokeW || tile.Top - _tplPad <= strokeW
                        || tile.Right + _tplPad >= w - strokeW || tile.Bottom + _tplPad >= h - strokeW)
                    {
                        canStamp = false;
                        break;
                    }
                }
            }
            if (canStamp)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
                {
                    var app = _apps[i];
                    NativeMethods.RECT tile = Logic.TileRect(ref _layout, slot);
                    Bitmap tpl = app.Thumb != IntPtr.Zero ? _cardThumbTemplate : _cardSolidTemplate;
                    g.DrawImage(tpl, tile.Left - _tplPad, tile.Top - _tplPad, tpl.Width, tpl.Height);
                }
                g.CompositingMode = CompositingMode.SourceOver;
                for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
                    DrawCardHeader(g, _apps[i], Logic.TileRect(ref _layout, slot));
                return;
            }
            for (int i = _pageStart, slot = 0; i < pageEnd; ++i, ++slot)
                DrawCardDirect(g, _apps[i], Logic.TileRect(ref _layout, slot), light);
        }

        static void DrawPageIndicator(Graphics g, int w, int h, bool light)
        {
            int totalPages = ChromeTotalPages();
            if (totalPages <= 1) return;
            int cur = _pageStart / Math.Max(1, _layout.pageSize) + 1;
            var rect = new RectangleF(_layout.pad, h - _layout.pad, w - 2 * _layout.pad, _layout.pad);
            g.DrawString(cur + " / " + totalPages, _headerFont, _headerBrush, rect, _pageFormat);
        }

        // Pushes the persistent surface to the layered chrome window, using a
        // dirty rectangle for same-page focus moves when already visible.
        static void SubmitChrome(int w, int h, IntPtr screenDc, bool showWindow, NativeMethods.RECT? dirtyRect)
        {
            if (_chrome == null || !_chrome.IsHandleCreated || _chromeMemDc == IntPtr.Zero) return;
            var dst = new NativeMethods.POINT { X = _layout.panelX, Y = _layout.panelY };
            var size = new NativeMethods.SIZE { cx = w, cy = h };
            var src = new NativeMethods.POINT { X = 0, Y = 0 };
            var blend = new NativeMethods.BLENDFUNCTION { BlendOp = NativeMethods.AC_SRC_OVER, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = NativeMethods.AC_SRC_ALPHA };

            bool updated = false;
            if (dirtyRect.HasValue
                && dirtyRect.Value.Right > dirtyRect.Value.Left && dirtyRect.Value.Bottom > dirtyRect.Value.Top
                && _submittedChromeSlot == _activeChrome
                && ChromeSubmissionMatches(w, h) && NativeMethods.IsWindowVisible(_chrome.Handle))
            {
                NativeMethods.RECT dirty = dirtyRect.Value;
                GCHandle hDst = GCHandle.Alloc(dst, GCHandleType.Pinned);
                GCHandle hSize = GCHandle.Alloc(size, GCHandleType.Pinned);
                GCHandle hSrc = GCHandle.Alloc(src, GCHandleType.Pinned);
                GCHandle hBlend = GCHandle.Alloc(blend, GCHandleType.Pinned);
                GCHandle hDirty = GCHandle.Alloc(dirty, GCHandleType.Pinned);
                try
                {
                    var info = new NativeMethods.UPDATELAYEREDWINDOWINFO
                    {
                        cbSize = Marshal.SizeOf(typeof(NativeMethods.UPDATELAYEREDWINDOWINFO)),
                        hdcDst = screenDc,
                        pptDst = hDst.AddrOfPinnedObject(),
                        psize = hSize.AddrOfPinnedObject(),
                        hdcSrc = _chromeMemDc,
                        pptSrc = hSrc.AddrOfPinnedObject(),
                        crKey = 0,
                        pblend = hBlend.AddrOfPinnedObject(),
                        dwFlags = NativeMethods.ULW_ALPHA,
                        prcDirty = hDirty.AddrOfPinnedObject()
                    };
                    updated = NativeMethods.UpdateLayeredWindowIndirect(_chrome.Handle, ref info);
                }
                finally
                {
                    hDirty.Free();
                    hBlend.Free();
                    hSrc.Free();
                    hSize.Free();
                    hDst.Free();
                }
            }
            if (!updated)
            {
                bool ulw = NativeMethods.UpdateLayeredWindow(_chrome.Handle, screenDc, ref dst, ref size, _chromeMemDc, ref src, 0, ref blend, NativeMethods.ULW_ALPHA);
                if (!ulw)
                {
                    _chromeSubmittedOnce = false;
                    Log("NativeMethods.UpdateLayeredWindow failed err=" + Marshal.GetLastWin32Error());
                    return;
                }
                _chromeSubmittedOnce = true;
                _submittedChromeSlot = _activeChrome;
                _chromeSubmittedHwnd = _chrome.Handle;
                _chromeSubmittedX = dst.X; _chromeSubmittedY = dst.Y; _chromeSubmittedW = w; _chromeSubmittedH = h;
            }
            if (showWindow && !NativeMethods.IsWindowVisible(_chrome.Handle))
                RevealOverlay();
        }

        static GraphicsPath RoundRect(int l, int t, int r, int b, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            if (d <= 0 || d >= r - l || d >= b - t) { p.AddRectangle(new Rectangle(l, t, r - l, b - t)); return p; }
            p.AddArc(l, t, d, d, 180, 90);
            p.AddArc(r - d, t, d, d, 270, 90);
            p.AddArc(r - d, b - d, d, d, 0, 90);
            p.AddArc(l, b - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static GraphicsPath BottomRoundRect(RectangleF r, int rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            if (d <= 0 || d >= r.Width || d >= r.Height) { p.AddRectangle(r); return p; }
            p.AddLine(r.X, r.Y, r.Right, r.Y);
            p.AddLine(r.Right, r.Y, r.Right, r.Bottom - rad);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ================= keyboard hook =================
        static bool AltDown()
        {
            return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LMENU) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RMENU) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
        }

        static bool WinDown()
        {
            return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;
        }

        static bool CtrlDown()
        {
            return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LCONTROL) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RCONTROL) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
        }

        // A Tab swallowed during a commit (see KbHookProc). Commit replays it
        // as a fresh session once the hand-over finishes, so a fast double-tap
        // advances two apps instead of losing the second gesture - and, just
        // as important, instead of leaking it to the native Alt+Tab.
        static bool _pendingStart;
        static bool _pendingReverse;

        static IntPtr KbHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var s = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));
                if (s.dwExtraInfo == (IntPtr)HookProbeTag.ToUInt64())
                {
                    _hookProbeSeen = true;
                    _lastProbeInputTime = s.time;
                    return (IntPtr)1;
                }
                if (s.dwExtraInfo == (IntPtr)ReplayInputTag.ToUInt64())
                    return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
                bool up = (s.flags & NativeMethods.LLKHF_UP) != 0;
                if (_committing && !_session && !_deferredPending)
                {
                    if (up) _handoffLastReleaseTime = s.time;
                    else _handoffInterveningInput = true;
                }
                if (_deferredPending)
                {
                    if (up) _deferredLastReleaseTime = s.time;
                    else CancelDeferredActivation();
                }
                if (s.vkCode == NativeMethods.VK_TAB && up)
                {
                    // If any repeat was forwarded (disable, commit or failed
                    // post), Windows needs the release to clear that key state.
                    bool consume = _tabHookDown && !_tabPassedDown;
                    _tabHookDown = false;
                    _tabPassedDown = false;
                    if (consume) return (IntPtr)1;
                }
                // A commit keeps the foreground hand-over in flight for up to
                // a few hundred milliseconds (a busy target thread can stall
                // SetForegroundWindow). A Tab pressed in that window used to
                // fall through to the native switcher, so the user saw our
                // overlay disappear and Windows' own Alt+Tab flash up behind
                // it. Swallow the gesture here instead: the down is latched
                // exactly like a normal session Tab, and the release block
                // above consumes its matching up.
                if (_enabled && _committing && s.vkCode == NativeMethods.VK_TAB && !up
                    && Logic.ShouldCaptureTab((s.flags & NativeMethods.LLKHF_ALTDOWN) != 0 || AltDown(), CtrlDown(), WinDown()))
                {
                    // Remember the gesture rather than dropping it: Commit
                    // replays it as a fresh session once the hand-over ends,
                    // so a fast double-tap still advances two apps.
                    _pendingStart = true;
                    _pendingReverse = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                    _hookEventTime = s.time;
                    _tabHookDown = true;
                    _tabPassedDown = false;
                    return (IntPtr)1;
                }
                if (_enabled && !_committing)
                {
                    if (s.vkCode == NativeMethods.VK_TAB && !up
                        && Logic.ShouldCaptureTab((s.flags & NativeMethods.LLKHF_ALTDOWN) != 0 || AltDown(), CtrlDown(), WinDown()))
                    {
                        bool reverse = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                        bool posted = !_session ? PostAt(NativeMethods.WM_APP_START, reverse ? 1 : 0)
                            : Post(reverse ? NativeMethods.WM_APP_PREV : NativeMethods.WM_APP_NEXT);
                        if (posted)
                        {
                            if (!_session) _hookEventTime = s.time;
                            _tabHookDown = true;
                            return (IntPtr)1;
                        }
                    }
                    if (_session && s.vkCode == NativeMethods.VK_ESCAPE)
                    {
                        if (up) Post(NativeMethods.WM_APP_CANCEL);
                        return (IntPtr)1;
                    }
                    if (_session && s.vkCode >= NativeMethods.VK_LEFT && s.vkCode <= NativeMethods.VK_DOWN)
                    {
                        uint bit = 1u << (int)(s.vkCode - NativeMethods.VK_LEFT);
                        if (up)
                        {
                            if ((_navKeysDownMask & bit) != 0)
                            {
                                _navKeysDownMask &= ~bit;
                                return (IntPtr)1;
                            }
                        }
                        else
                        {
                            bool postedNav = s.vkCode == NativeMethods.VK_RIGHT ? Post(NativeMethods.WM_APP_NEXT)
                                : s.vkCode == NativeMethods.VK_LEFT ? Post(NativeMethods.WM_APP_PREV)
                                : PostAt(NativeMethods.WM_APP_MOVE_ROW, s.vkCode == NativeMethods.VK_UP ? -1 : 1);
                            if (postedNav)
                            {
                                _navKeysDownMask |= bit;
                                return (IntPtr)1;
                            }
                        }
                    }
                    if (_session && up && (s.vkCode == NativeMethods.VK_MENU
                        || s.vkCode == NativeMethods.VK_LMENU || s.vkCode == NativeMethods.VK_RMENU)
                        && !AltDown())
                        Post(NativeMethods.WM_APP_COMMIT);
                }
                if (s.vkCode == NativeMethods.VK_TAB && !up) _tabPassedDown = true;
            }
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // ================= mouse hook =================
        static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _committing && !_session && !_deferredPending)
            {
                int type = wParam.ToInt32();
                if (type == NativeMethods.WM_LBUTTONUP || type == 0x0205 || type == 0x0208 || type == 0x020C)
                {
                    var mouse = (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));
                    _handoffLastReleaseTime = mouse.time;
                }
                else _handoffInterveningInput = true;
            }
            if (nCode >= 0 && _deferredPending && !_session)
            {
                int eventType = wParam.ToInt32();
                if (eventType == NativeMethods.WM_LBUTTONUP || eventType == 0x0205 /*RBUTTONUP*/
                    || eventType == 0x0208 /*MBUTTONUP*/ || eventType == 0x020C /*XBUTTONUP*/)
                {
                    var mouse = (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));
                    _deferredLastReleaseTime = mouse.time;
                }
                else CancelDeferredActivation();
            }
            // A click-swallowed down must have its up swallowed even when
            // the posted commit/cancel already ended the session (and would
            // otherwise have uninstalled this hook). The latch therefore
            // lives outside the session gate and expires after 5 s.
            if (nCode >= 0 && _swallowMouseUp)
            {
                if (wParam.ToInt32() == NativeMethods.WM_LBUTTONUP)
                {
                    _swallowMouseUp = false;
                    if (!_session && !_deferredPending) UninstallMouseHook();
                    return (IntPtr)1;
                }
                if (unchecked(Environment.TickCount - _swallowMouseUpAt) > 5000)
                {
                    _swallowMouseUp = false;
                    if (!_session && !_deferredPending) UninstallMouseHook();
                }
            }
            if (nCode >= 0 && _session && _enabled)
            {
                int msg = wParam.ToInt32();
                var s = (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));
                if (msg == NativeMethods.WM_LBUTTONDOWN)
                {
                    bool insidePanel = s.pt.X >= _panelRect.Left && s.pt.X < _panelRect.Right
                                    && s.pt.Y >= _panelRect.Top && s.pt.Y < _panelRect.Bottom;
                    if (insidePanel)
                    {
                        int slot = SlotAtPhysical(s.pt.X, s.pt.Y);
                        if (slot >= 0)
                        {
                            // Swallow the matching up as well: the commit
                            // activates the target between down and up, so an
                            // unswallowed up would land in a window that never
                            // saw the press and could read it as a click.
                            _swallowMouseUp = true;
                            _swallowMouseUpAt = Environment.TickCount;
                            _pendingCommitKey = _pageStart + slot < _apps.Count
                                ? _apps[_pageStart + slot].Key : null;
                            PostAt(NativeMethods.WM_APP_COMMITAT, _pageStart + slot);
                            return (IntPtr)1;
                        }
                        return IntPtr.Zero;   // panel background: ignore
                    }
                    _swallowMouseUp = true;   // outside click: commit is cancelled, up still belongs to us
                    _swallowMouseUpAt = Environment.TickCount;
                    Post(NativeMethods.WM_APP_CANCEL);
                    return (IntPtr)1;         // swallow outside clicks
                }
                if (msg == NativeMethods.WM_LBUTTONUP && _swallowMouseUp)
                {
                    _swallowMouseUp = false;
                    return (IntPtr)1;
                }
                if (msg == NativeMethods.WM_MOUSEWHEEL)
                {
                    short delta = (short)((s.mouseData >> 16) & 0xFFFF);
                    Post(delta > 0 ? NativeMethods.WM_APP_PREV : NativeMethods.WM_APP_NEXT);
                    return (IntPtr)1;
                }
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        // Set when the overlay consumed a left button down; its matching up is
        // consumed too so it cannot reach the window the commit just activated.
        static bool _swallowMouseUp;
        static int _swallowMouseUpAt;

        // Hit-test rect of the overlay, in physical screen coordinates. The
        // mouse hook compares against it; it has to follow a relayout (a
        // window closing mid-cycle resizes the panel).
        static void UpdatePanelRect()
        {
            _panelRect = new NativeMethods.RECT
            {
                Left = _layout.panelX,
                Top = _layout.panelY,
                Right = _layout.panelX + _layout.panelW,
                Bottom = _layout.panelY + _layout.panelH
            };
        }

        static void InstallMouseHook()
        {
            UpdatePanelRect();
            if (_mouseHook == IntPtr.Zero)
                _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, NativeMethods.GetModuleHandle(null), 0);
        }

        static void UninstallMouseHook()
        {
            // A session that ended between the down and its up leaves the
            // latch set; clear it so the NEXT session does not swallow a
            // press it never asked for.
            _swallowMouseUp = false;
            if (_mouseHook != IntPtr.Zero) { NativeMethods.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        }

        static int SlotAtPhysical(int px, int py)
        {
            int lx = px - _panelRect.Left, ly = py - _panelRect.Top;
            for (int slot = 0; slot < _layout.pageSize; slot++)
            {
                NativeMethods.RECT t = Logic.TileRect(ref _layout, slot);
                if (lx >= t.Left && lx < t.Right && ly >= t.Top && ly < t.Bottom)
                    return slot;
            }
            return -1;
        }

        // ================= infra =================

        static bool HasProtectedAcl(FileSystemSecurity security)
        {
            string owner = security.GetOwner(typeof(SecurityIdentifier)).Value;
            if (!TrustedOwner(owner)) return false;
            const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData
                | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes
                | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
                | (FileSystemRights)0x50000000; // GENERIC_WRITE | GENERIC_ALL
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow
                    && (rule.FileSystemRights & writes) != 0
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                    && !TrustedOwner(rule.IdentityReference.Value)) return false;
            }
            return true;
        }

        static bool TrustedOwner(string sid)
        {
            return sid == "S-1-5-18" || sid == "S-1-5-32-544"
                || sid == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        }

        // A per-user interactive logon task can launch our elevated manifest
        // without a UAC prompt at every logon. It follows the installed exe,
        // so an in-place update needs no task rewrite or second executable.
        sealed class StartupTask : IDisposable
        {
            readonly string _name, _exe, _sid;
            object _service, _folder;

            internal StartupTask(string name, string exe, string sid)
            {
                _name = name; _exe = Path.GetFullPath(exe); _sid = sid;
                try
                {
                    _service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                    ((dynamic)_service).Connect();
                    _folder = ((dynamic)_service).GetFolder("\\");
                }
                catch { Dispose(); throw; }
            }

            internal static StartupTask Open()
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    string sid = identity.User.Value;
                    return new StartupTask("AppHopper-" + sid, Application.ExecutablePath, sid);
                }
            }

            object Find()
            {
                try { return ((dynamic)_folder).GetTask(_name); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            }

            internal bool Enabled()
            {
                object task = Find();
                if (task == null) return false;
                try
                {
                    return ((dynamic)task).Enabled
                        && Matches((string)((dynamic)task).Xml, _exe, _sid);
                }
                finally { Marshal.ReleaseComObject(task); }
            }

            internal void Set(bool add)
            {
                if (add)
                {
                    // Only SYSTEM and administrators may modify the task.
                    // Portable installations use their current executable path.
                    object task = ((dynamic)_folder).RegisterTask(_name, Xml(_exe, _sid),
                        6 /*CREATE_OR_UPDATE*/, _sid, null, 3 /*INTERACTIVE_TOKEN*/,
                        "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
                    Marshal.ReleaseComObject(task);
                }
                else
                {
                    object task = Find();
                    if (task != null)
                    {
                        Marshal.ReleaseComObject(task);
                        ((dynamic)_folder).DeleteTask(_name, 0);
                    }
                }
            }

            internal static string Xml(string exe, string sid)
            {
                string command = System.Security.SecurityElement.Escape(Path.GetFullPath(exe));
                string directory = System.Security.SecurityElement.Escape(Path.GetDirectoryName(Path.GetFullPath(exe)));
                string user = System.Security.SecurityElement.Escape(sid);
                return "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                    + "<RegistrationInfo><Description>Start AppHopper when this user signs in.</Description></RegistrationInfo>"
                    + "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId></LogonTrigger></Triggers>"
                    + "<Principals><Principal id=\"User\"><UserId>" + user + "</UserId>"
                    + "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
                    + "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
                    + "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
                    + "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
                    + "<StartWhenAvailable>true</StartWhenAvailable><AllowStartOnDemand>true</AllowStartOnDemand>"
                    + "<Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>"
                    + "<Actions Context=\"User\"><Exec><Command>" + command + "</Command>"
                    + "<WorkingDirectory>" + directory + "</WorkingDirectory></Exec></Actions></Task>";
            }

            internal static bool Matches(string xml, string exe, string sid)
            {
                var document = new System.Xml.XmlDocument();
                document.XmlResolver = null;
                document.LoadXml(xml);
                var namespaces = new System.Xml.XmlNamespaceManager(document.NameTable);
                namespaces.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
                var actions = document.SelectNodes("/t:Task/t:Actions/*", namespaces);
                var principals = document.SelectNodes("/t:Task/t:Principals/t:Principal", namespaces);
                var triggers = document.SelectNodes("/t:Task/t:Triggers/*", namespaces);
                if (actions.Count != 1 || principals.Count != 1 || triggers.Count != 1) return false;
                return Text(document, namespaces, "/t:Task/t:Actions/t:Exec/t:Command")
                        .Equals(Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)
                    && SameUser(Text(document, namespaces, "/t:Task/t:Principals/t:Principal/t:UserId"), sid)
                    && Text(document, namespaces, "/t:Task/t:Principals/t:Principal/t:LogonType") == "InteractiveToken"
                    && Text(document, namespaces, "/t:Task/t:Principals/t:Principal/t:RunLevel") == "HighestAvailable"
                    && SameUser(Text(document, namespaces, "/t:Task/t:Triggers/t:LogonTrigger/t:UserId"), sid)
                    && Text(document, namespaces, "/t:Task/t:Triggers/t:LogonTrigger/t:Enabled") != "false"
                    && Text(document, namespaces, "/t:Task/t:Settings/t:Enabled") != "false";
            }

            static bool SameUser(string account, string sid)
            {
                if (account == sid) return true;
                if (string.IsNullOrEmpty(account) || account.StartsWith("S-1-", StringComparison.Ordinal)) return false;
                // Task Scheduler may serialize a trigger's SID as DOMAIN\user.
                try { return ((SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier))).Value == sid; }
                catch (IdentityNotMappedException) { return false; }
                catch (ArgumentException) { return false; }
            }

            static string Text(System.Xml.XmlDocument document, System.Xml.XmlNamespaceManager namespaces, string xpath)
            {
                var node = document.SelectSingleNode(xpath, namespaces);
                return node == null ? "" : node.InnerText;
            }

            public void Dispose()
            {
                if (_folder != null) { Marshal.ReleaseComObject(_folder); _folder = null; }
                if (_service != null) { Marshal.ReleaseComObject(_service); _service = null; }
            }
        }

        static void SetStartup(bool add)
        {
            using (var task = StartupTask.Open()) task.Set(add);
            // Remove our obsolete Run entry only after the task operation
            // succeeds; never modify other applications' startup entries.
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (key != null) key.DeleteValue("AppHopper", false);
        }

        static bool StartupEnabled()
        {
            try { using (var task = StartupTask.Open()) return task.Enabled(); }
            catch (COMException ex) { Log("autostart query failed: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Log("autostart query failed: " + ex.Message); }
            return false;
        }

        static void MigrateStartup()
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (key == null || !string.Equals(key.GetValue("AppHopper") as string,
                    "\"" + Application.ExecutablePath + "\"", StringComparison.OrdinalIgnoreCase)) return;
            }
            SetStartup(true);
        }

        // ================= on-demand GitHub updates =================
        // A protected copy of this version replaces the exe after our exit.
        // Downloaded code is never executed before checking GitHub's digest.
        static class Updates
        {
            const string Api = "https://api.github.com/repos/informalgit/AppHopper/releases/latest";
            const string DownloadRoot = "https://github.com/informalgit/AppHopper/releases/download/";
            const long MaxAssetSize = 64 * 1024 * 1024;
            static bool _busy; // UI-thread-owned: one check/confirmation/download at a time

            internal sealed class Release
            {
                internal string Tag, Digest, Url;
                internal Version Version;
                internal long Size;
            }

            internal static Version ParseVersion(string value)
            {
                Version version;
                if (value != null && value.StartsWith("v", StringComparison.Ordinal)) value = value.Substring(1);
                if (!Version.TryParse(value, out version)) throw new InvalidDataException("Invalid release version.");
                return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
            }

            internal static Release ParseRelease(string json)
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
                var data = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (data == null || (bool)data["draft"] || (bool)data["prerelease"])
                    throw new InvalidDataException("The release is not a public stable release.");
                string tag = (string)data["tag_name"];
                Version version = ParseVersion(tag);
                string expectedUrl = DownloadRoot + Uri.EscapeDataString(tag) + "/AppHopper.exe";
                Release found = null;
                foreach (object item in (object[])data["assets"])
                {
                    var asset = item as Dictionary<string, object>;
                    if (asset == null || !string.Equals(asset["name"] as string, "AppHopper.exe", StringComparison.Ordinal)) continue;
                    if (found != null) throw new InvalidDataException("Duplicate AppHopper.exe assets.");
                    string digest = asset.ContainsKey("digest") ? asset["digest"] as string : null;
                    if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !ValidHash(digest.Substring(7)))
                        throw new InvalidDataException("The release asset has no valid SHA-256 digest.");
                    string url = asset["browser_download_url"] as string;
                    long size = Convert.ToInt64(asset["size"]);
                    if (url != expectedUrl || size <= 0 || size > MaxAssetSize)
                        throw new InvalidDataException("Invalid release download URL or size.");
                    found = new Release { Tag = tag, Version = version, Digest = digest.Substring(7), Url = url, Size = size };
                }
                if (found == null) throw new InvalidDataException("This release has no AppHopper.exe asset.");
                return found;
            }

            static bool ValidHash(string value)
            {
                if (value == null || value.Length != 64) return false;
                foreach (char c in value)
                    if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f') && !(c >= 'A' && c <= 'F')) return false;
                return true;
            }

            static HttpWebRequest Request(string url)
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2 on .NET Framework 4
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = "AppHopper/" + AppVersion;
                request.Timeout = 30000;
                request.ReadWriteTimeout = 30000;
                return request;
            }

            internal static Release Latest()
            {
                var request = Request(Api);
                request.Accept = "application/vnd.github+json";
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return ParseRelease(reader.ReadToEnd());
            }

            internal static string HashFile(string path)
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var hash = SHA256.Create())
                    return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }

            internal static FileStream LockVerifiedExecutable(string path, string expectedHash)
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The installed executable is redirected.");
                    using (var hash = SHA256.Create())
                        if (!string.Equals(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""),
                            expectedHash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The installed executable changed before launch.");
                    // Keep this handle open through launch: no writes, deletes or replacement.
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }

            internal static void Download(Release release, string path)
            {
                using (var response = (HttpWebResponse)Request(release.Url).GetResponse())
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var hash = SHA256.Create())
                {
                    byte[] buffer = new byte[32768];
                    long total = 0;
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        total += count;
                        if (total > release.Size) throw new InvalidDataException("The download exceeds its published size.");
                        output.Write(buffer, 0, count);
                        hash.TransformBlock(buffer, 0, count, null, 0);
                    }
                    hash.TransformFinalBlock(buffer, 0, 0);
                    string digest = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                    if (total != release.Size || !string.Equals(digest, release.Digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Download verification failed. The existing application was not changed.");
                }
                if (ParseVersion(FileVersionInfo.GetVersionInfo(path).FileVersion) != release.Version)
                    throw new InvalidDataException("The executable version does not match the release.");
            }

            static string StagePath(string id)
            {
                Guid guid;
                if (!Guid.TryParseExact(id, "N", out guid)) throw new InvalidDataException("Invalid update transaction.");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AppHopper-update-" + id);
            }

            internal static string CreateStage(string id)
            {
                string path = StagePath(id);
                if (Directory.Exists(path)) throw new IOException("The update directory already exists.");
                var security = new DirectorySecurity();
                security.SetOwner(new SecurityIdentifier("S-1-5-32-544"));
                security.SetAccessRuleProtection(true, false);
                foreach (string sid in new string[] { "S-1-5-18", "S-1-5-32-544" })
                    security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.CreateDirectory(path, security);
                ValidateStage(path);
                return path;
            }

            static void ValidateStage(string path)
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !HasProtectedAcl(Directory.GetAccessControl(path)))
                    throw new UnauthorizedAccessException("The update directory is not protected.");
                string root = Path.GetDirectoryName(path);
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("The update root is redirected.");
                var security = Directory.GetAccessControl(root);
                if (!TrustedOwner(security.GetOwner(typeof(SecurityIdentifier)).Value))
                    throw new UnauthorizedAccessException("The update root has an untrusted owner.");
                const FileSystemRights mutation = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
                    | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x10000000;
                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0
                        && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 && !TrustedOwner(rule.IdentityReference.Value))
                        throw new UnauthorizedAccessException("The update root permits untrusted deletion.");
            }

            static EventWaitHandle MakeEvent(string name)
            {
                var security = new EventWaitHandleSecurity();
                foreach (string sid in new string[] { "S-1-5-18", "S-1-5-32-544" })
                    security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(sid), EventWaitHandleRights.FullControl, AccessControlType.Allow));
                security.SetAccessRuleProtection(true, false);
                bool created;
                var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out created, security);
                if (!created) { handle.Dispose(); throw new IOException("The update signal already exists."); }
                return handle;
            }

            static string LaunchArguments(int flags)
            {
                return ((flags & 4) != 0 ? " --log-verbose" : (flags & 2) != 0 ? " --log" : "")
                    + ((flags & 1) != 0 ? " --disabled" : "");
            }

            static Process Start(string path, string arguments)
            {
                return Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) });
            }

            static void Cleanup(string stage, bool helperRunning)
            {
                foreach (string name in new string[] { "AppHopper.exe", "status.txt", "helper.exe" })
                {
                    string path = Path.Combine(stage, name);
                    if (helperRunning && name == "helper.exe")
                    {
                        NativeMethods.MoveFileEx(path, null, 4); // mapped helper: delete at the next reboot
                        continue;
                    }
                    if (File.Exists(path)) File.Delete(path);
                }
                if (helperRunning) NativeMethods.MoveFileEx(stage, null, 4);
                else Directory.Delete(stage);
            }

            static void Prepare(Release release, string target, int flags)
            {
                string id = Guid.NewGuid().ToString("N");
                string stage = CreateStage(id);
                Process helper = null;
                bool handedOff = false;
                try
                {
                    Download(release, Path.Combine(stage, "AppHopper.exe"));
                    File.Copy(target, Path.Combine(stage, "helper.exe"));
                    using (var signal = MakeEvent("Local\\AppHopperUpdatePrepare-" + id))
                    using (var parent = Process.GetCurrentProcess())
                    {
                        helper = Start(Path.Combine(stage, "helper.exe"), "--apply-update " + parent.Id + " " + parent.StartTime.Ticks
                            + " \"" + target + "\" " + release.Digest + " " + release.Version + " " + id + " " + flags);
                        if (!signal.WaitOne(20000)) throw new IOException("The update helper did not respond.");
                        string status = File.ReadAllText(Path.Combine(stage, "status.txt"));
                        if (status != "ready") throw new IOException(status);
                        handedOff = true;
                    }
                }
                finally
                {
                    if (helper != null)
                    {
                        if (!handedOff && !helper.HasExited) { helper.Kill(); helper.WaitForExit(); }
                        helper.Dispose();
                    }
                    if (!handedOff)
                    {
                        // Cleanup must not replace the original preparation error.
                        try { Cleanup(stage, false); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }

            static void Idle(MenuItem item)
            {
                _busy = false;
                item.Enabled = true;
                item.Text = "Get updates...";
            }

            internal static void Click(MenuItem item, MenuItem exit)
            {
                if (_busy) return;
                _busy = true;
                item.Enabled = false;
                item.Text = "Checking for updates...";
                var check = new BackgroundWorker();
                check.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = Latest(); };
                check.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e)
                {
                    check.Dispose();
                    if (_exitRequested) return;
                    if (e.Error != null) { MessageBox.Show("Unable to check for updates.\n\n" + e.Error.Message, "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Warning); Idle(item); return; }
                    var release = (Release)e.Result;
                    if (release.Version <= ParseVersion(AppVersion))
                    {
                        MessageBox.Show("You are already running the latest version (" + AppVersion + ").", "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        Idle(item);
                        return;
                    }
                    if (MessageBox.Show("AppHopper " + release.Tag + " is available.\nDownload, replace this executable and restart now?",
                        "AppHopper", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { Idle(item); return; }
                    item.Enabled = false;
                    item.Text = "Downloading update...";
                    exit.Enabled = false;
                    string target = Application.ExecutablePath;
                    int flags = (_enabled ? 0 : 1) | (_log != null ? 2 : 0) | (_logVerbose ? 4 : 0);
                    var download = new BackgroundWorker();
                    download.DoWork += delegate { Prepare(release, target, flags); };
                    download.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs result)
                    {
                        download.Dispose();
                        if (result.Error == null) { RequestExit(); return; }
                        exit.Enabled = true;
                        MessageBox.Show("The update was not installed. AppHopper is still running.\n\n" + result.Error.Message,
                            "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        Idle(item);
                    };
                    download.RunWorkerAsync();
                };
                check.RunWorkerAsync();
            }

            internal static void SignalStarted(string id)
            {
                Guid parsed;
                if (!Guid.TryParseExact(id, "N", out parsed)) throw new InvalidDataException("Invalid startup signal.");
                using (var signal = EventWaitHandle.OpenExisting("Local\\AppHopperUpdateStart-" + id, EventWaitHandleRights.Modify))
                    signal.Set();
            }

            static List<Microsoft.Win32.SafeHandles.SafeFileHandle> LockTargetDirectories(string target)
            {
                var handles = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
                try
                {
                    string root = Path.GetPathRoot(target);
                    if (root.StartsWith("\\\\", StringComparison.Ordinal)) throw new IOException("Updates require a local executable.");
                    for (string dir = Path.GetDirectoryName(target); dir != null && dir != root; dir = Path.GetDirectoryName(dir))
                    {
                        // Deny rename/reparse mutation while the elevated helper
                        // uses this path, including portable user-writable installs.
                        var handle = NativeMethods.CreateFile(dir, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                        if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                        handles.Add(handle);
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("The installation directory is redirected.");
                    }
                    return handles;
                }
                catch
                {
                    foreach (var handle in handles) handle.Dispose();
                    throw;
                }
            }

            internal static void Apply(string[] args)
            {
                string stage = null, target = null, backup = null;
                string replacementStage = null;
                Microsoft.Win32.SafeHandles.SafeFileHandle replacementDirectory = null;
                Process parent = null, child = null;
                FileStream launchLock = null;
                List<Microsoft.Win32.SafeHandles.SafeFileHandle> directories = null;
                bool replaced = false, prepared = false, validated = false;
                int flags = 0;
                try
                {
                    if (args.Length != 8) throw new InvalidDataException("Invalid updater arguments.");
                    stage = StagePath(args[6]);
                    ValidateStage(stage);
                    if (!string.Equals(Application.ExecutablePath, Path.Combine(stage, "helper.exe"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The updater is not running from its protected directory.");
                    validated = true;
                    target = Path.GetFullPath(args[3]);
                    directories = LockTargetDirectories(target);
                    if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new IOException("The target is redirected.");
                    parent = Process.GetProcessById(int.Parse(args[1]));
                    if (parent.StartTime.Ticks != long.Parse(args[2])
                        || !string.Equals(parent.MainModule.FileName, target, StringComparison.OrdinalIgnoreCase)
                        || HashFile(target) != HashFile(Application.ExecutablePath))
                        throw new InvalidDataException("The updater does not match its running parent.");
                    string candidate = Path.Combine(stage, "AppHopper.exe");
                    Version version = ParseVersion(args[5]);
                    if (!ValidHash(args[4]) || !string.Equals(HashFile(candidate), args[4], StringComparison.OrdinalIgnoreCase)
                        || ParseVersion(FileVersionInfo.GetVersionInfo(candidate).FileVersion) != version
                        || version <= ParseVersion(AppVersion))
                        throw new InvalidDataException("The candidate is not a verified newer version.");
                    flags = int.Parse(args[7]);
                    if (flags < 0 || flags > 7) throw new InvalidDataException("Invalid restart flags.");
                    backup = target + "." + args[6] + ".bak";
                    if (!string.Equals(Path.GetPathRoot(candidate), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                    {
                        // ReplaceFile requires both executables on the same volume.
                        // Keep the helper in ProgramData; lock a protected local stage
                        // before copying into a potentially user-writable install path.
                        string path = Path.Combine(Path.GetDirectoryName(target), ".AppHopper-update-" + args[6]);
                        if (Directory.Exists(path)) throw new IOException("The replacement directory already exists.");
                        Directory.CreateDirectory(path, Directory.GetAccessControl(stage));
                        replacementDirectory = NativeMethods.CreateFile(path, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                        if (replacementDirectory.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                            || !HasProtectedAcl(Directory.GetAccessControl(path)))
                            throw new UnauthorizedAccessException("The replacement directory is not protected.");
                        replacementStage = path;
                        string localCandidate = Path.Combine(path, "AppHopper.exe");
                        File.Copy(candidate, localCandidate, false);
                        candidate = localCandidate;
                    }
                    File.WriteAllText(Path.Combine(stage, "status.txt"), "ready");
                    using (var signal = EventWaitHandle.OpenExisting("Local\\AppHopperUpdatePrepare-" + args[6], EventWaitHandleRights.Modify))
                        signal.Set();
                    prepared = true;
                    if (!parent.WaitForExit(30000)) throw new IOException("The original application did not exit; no file was replaced.");
                    using (var started = MakeEvent("Local\\AppHopperUpdateStart-" + args[6]))
                    {
                        File.Replace(candidate, target, backup);
                        replaced = true;
                        launchLock = LockVerifiedExecutable(target, args[4]);
                        child = Start(target, "--update-started " + args[6] + LaunchArguments(flags));
                        if (!started.WaitOne(15000) || child.HasExited)
                            throw new IOException("The new version did not complete startup.");
                        System.Threading.Thread.Sleep(1000);
                        if (child.HasExited)
                            throw new IOException("The new version exited during the stability window.");
                        File.Delete(backup);
                    }
                }
                catch (Exception error)
                {
                    Environment.ExitCode = 1;
                    string message = error.Message;
                    try
                    {
                        if (replaced)
                        {
                            if (child != null && !child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                            if (launchLock != null) { launchLock.Dispose(); launchLock = null; }
                            using (var verifiedBackup = LockVerifiedExecutable(backup, HashFile(Application.ExecutablePath))) { }
                            File.Replace(backup, target, null);
                        }
                        if (prepared && parent != null && parent.HasExited && target != null)
                            using (var verifiedOriginal = LockVerifiedExecutable(target, HashFile(Application.ExecutablePath)))
                                Start(target, LaunchArguments(flags)).Dispose();
                    }
                    catch (Exception rollback)
                    {
                        message += "\nRecovery failed: " + rollback.Message + "\nBackup: " + backup;
                    }
                    if (prepared) MessageBox.Show("Update failed.\n\n" + message, "AppHopper update", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    else if (validated)
                    {
                        File.WriteAllText(Path.Combine(stage, "status.txt"), message);
                        using (var signal = EventWaitHandle.OpenExisting("Local\\AppHopperUpdatePrepare-" + args[6], EventWaitHandleRights.Modify))
                            signal.Set();
                    }
                }
                finally
                {
                    if (launchLock != null) launchLock.Dispose();
                    if (child != null) child.Dispose();
                    if (parent != null) parent.Dispose();
                    if (replacementStage != null)
                    {
                        // Remove the candidate while its directory cannot be renamed.
                        try { File.Delete(Path.Combine(replacementStage, "AppHopper.exe")); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    if (replacementDirectory != null) replacementDirectory.Dispose();
                    if (replacementStage != null)
                    {
                        try { Directory.Delete(replacementStage); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    if (directories != null) foreach (var handle in directories) handle.Dispose();
                    if (prepared)
                    {
                        try { Cleanup(stage, true); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
        }

        // ================= self-test =================
        // Run by `AppHopper.exe --self-test`. Everything lives in this binary:
        // there are no separate test executables to compile, ship or keep in
        // sync. The suite is checked in Main BEFORE the single-instance
        // mutex, so it also runs while the switcher is already up.
        static int _testFailures;

        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        static void Test(string name, Action body)
        {
            try { body(); Console.WriteLine("PASS " + name); }
            catch (Exception e) { _testFailures++; Console.WriteLine("FAIL " + name + ": " + e.Message); }
        }

        // Swap in a throwaway log sink so the assertions can read what would
        // have been written, without touching the real file.
        static string CaptureLog(Action body)
        {
            var bytes = new MemoryStream();
            var writer = new StreamWriter(bytes, new UTF8Encoding(false));
            StreamWriter previous = _log;
            long previousBytes = _logBytes;
            _log = writer;
            _logBytes = 0;
            try { body(); writer.Flush(); return Encoding.UTF8.GetString(bytes.ToArray()); }
            finally { _log = previous; _logBytes = previousBytes; writer.Dispose(); }
        }

        // Drives the low-level hook with one synthetic keystroke and returns
        // its raw disposition. Non-zero means "swallowed". The pass-through
        // value itself comes from CallNextHookEx and is unspecified when no
        // hook is installed, so assertions target our own return of 1 and the
        // latches it maintains - never the pass-through value.
        static IntPtr Hook(uint vk, uint flags, IntPtr tag)
        {
            NativeMethods.KBDLLHOOKSTRUCT data = new NativeMethods.KBDLLHOOKSTRUCT();
            data.vkCode = vk;
            data.flags = flags;
            data.dwExtraInfo = tag;
            IntPtr memory = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.KBDLLHOOKSTRUCT)));
            try
            {
                Marshal.StructureToPtr(data, memory, false);
                return KbHookProc(0, new IntPtr((flags & NativeMethods.LLKHF_UP) != 0 ? 0x101 : 0x100), memory);
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        static bool Swallowed(IntPtr disposition) { return disposition == new IntPtr(1); }

        static FileSecurity TestAcl(string owner, string writer)
        {
            var acl = new FileSecurity();
            acl.SetOwner(new SecurityIdentifier(owner));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-544"), FileSystemRights.FullControl, AccessControlType.Allow));
            if (writer != null) acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(writer), FileSystemRights.Write, AccessControlType.Allow));
            return acl;
        }

        // State every test restores before it exits; a failure must not leak
        // into the next one.
        static bool[] HeldKeys(NativeMethods.INPUT[] inputs, int count, bool[] held)
        {
            for (int i = 0; i < count; i++)
            {
                NativeMethods.INPUT input = inputs[i];
                held[input.data.keyboard.wVk] = (input.data.keyboard.dwFlags & NativeMethods.KEYEVENTF_KEYUP) == 0;
            }
            return held;
        }

        // True when the icon still converts to a usable bitmap. Used by the
        // ownership test: an Icon whose handle has been destroyed underneath it
        // throws here instead of silently rendering garbage.
        static bool RendersAsIcon(Icon icon)
        {
            if (icon == null || icon.Handle == IntPtr.Zero) return false;
            try
            {
                using (Bitmap bmp = icon.ToBitmap()) return bmp.Width > 0 && bmp.Height > 0;
            }
            catch { return false; }
        }

        sealed class GroupingTestForm : Form
        {
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get
                {
                    var parameters = base.CreateParams;
                    parameters.ExStyle |= NativeMethods.WS_EX_APPWINDOW;
                    return parameters;
                }
            }
        }

        static void WaitForHookProbe()
        {
            var wait = Stopwatch.StartNew();
            while (!_hookProbeSeen && wait.ElapsedMilliseconds < 1000)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
        }

        static void WaitForHookTestIdle()
        {
            var wait = Stopwatch.StartNew();
            while (HookKeysDown() && wait.ElapsedMilliseconds < 10000)
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
            Check(!HookKeysDown(), "keyboard or mouse remained held during test");
        }

        static bool RunHookRecoveryTests()
        {
            _testFailures = 0;
            _hookProc = KbHookProc;
            Test("Alt release watchdog stops at idle and closes a session without a release message", delegate
            {
                WaitForHookTestIdle();
                using (_sessionWatchdog = CreateSessionWatchdog())
                {
                    try
                    {
                        Check(!_sessionWatchdog.Enabled, "watchdog started outside a session");
                        SetSessionActive(true);
                        Check(_sessionWatchdog.Enabled, "watchdog did not start with the session");
                        var wait = Stopwatch.StartNew();
                        while (_session && wait.ElapsedMilliseconds < 1000)
                        {
                            Application.DoEvents();
                            Thread.Sleep(5);
                        }
                        Check(!_session && !_sessionWatchdog.Enabled, "watchdog did not return to idle after Alt was up");
                    }
                    finally
                    {
                        SetSessionActive(false);
                        _sessionWatchdog = null;
                    }
                }
            });
            Test("real removed keyboard hook is detected and recovers input callbacks", delegate
            {
                try
                {
                    Check(InstallKeyboardHook("test setup"), "initial hook installation failed");
                    Check(SendHookProbe(0), "initial input probe was blocked by the desktop");
                    WaitForHookProbe();
                    Check(_hookProbeSeen, "initial hook never received Windows input");
                    IntPtr stale = _hook;
                    Check(NativeMethods.UnhookWindowsHookEx(stale), "could not remove the real hook");
                    // Deliberately keep the stale handle, just as after silent
                    // removal by Windows: a nonzero field proves nothing.
                    Check(SendHookProbe(2000), "missing-hook input probe was blocked");
                    WaitForHookProbe();
                    Check(!_hookProbeSeen, "removed hook still received input");
                    WaitForHookTestIdle();
                    HookHealthTick(2000 + HookProbeTimeoutMs + 1);
                    WaitForHookProbe();
                    Check(_hookProbeSeen, "lost hook was not restored: Windows input callback still missing; keys=" + HookKeysDown() + " desktop=" + HookInputDesktopAvailable() + " enabled=" + _enabled);
                    Check(_hook != IntPtr.Zero, "recovery left no hook");
                    for (int cycle = 1; cycle <= 3; cycle++)
                    {
                        HookHealthTick(4000 * cycle);
                        Check(NativeMethods.UnhookWindowsHookEx(_hook), "repeat removal failed");
                        Check(SendHookProbe(4000 * cycle + 2000), "repeat probe blocked");
                        WaitForHookProbe();
                        Check(!_hookProbeSeen, "repeat removal did not lose callbacks");
                        WaitForHookTestIdle();
                        HookHealthTick(4000 * cycle + 2000 + HookProbeTimeoutMs + 1);
                        WaitForHookProbe();
                        Check(_hookProbeSeen, "repeat loss failed to recover; keys=" + HookKeysDown() + " desktop=" + HookInputDesktopAvailable() + " enabled=" + _enabled + " now=" + (4000 * cycle + 2000 + HookProbeTimeoutMs + 1) + " next=" + _nextHookProbeAt);
                    }
                }
                finally
                {
                    if (_hook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                    _hookProbeSentAt = -1;
                }
            });
            Test("idle and probe input never cause a self-sustaining input loop", delegate
            {
                _lastCheckedInputTime = 123;
                _lastProbeInputTime = 456;
                Check(!HookInputNeedsProbe(123), "unchanged input started a probe");
                Check(!HookInputNeedsProbe(456), "probe input started another probe");
                Check(HookInputNeedsProbe(789), "new user input was ignored");
                _lastCheckedInputTime = uint.MaxValue;
                _lastProbeInputTime = 0;
                Check(HookInputNeedsProbe(1), "input clock wrap disabled health checks");
            });
            Test("the real watchdog timer restores a removed hook unattended", delegate
            {
                using (var timer = new System.Windows.Forms.Timer { Interval = 100 })
                {
                    try
                    {
                        Check(InstallKeyboardHook("timer test setup"), "initial install failed");
                        Check(SendHookProbe(HookClock.ElapsedMilliseconds), "initial timer probe blocked");
                        WaitForHookProbe();
                        Check(_hookProbeSeen, "initial timer hook did not work");
                        Check(NativeMethods.UnhookWindowsHookEx(_hook), "timer-test removal failed");
                        Check(SendHookProbe(HookClock.ElapsedMilliseconds), "timer loss probe blocked");
                        int generation = _hookGeneration;
                        _nextHookProbeAt = 0;
                        timer.Tick += delegate { HookHealthTick(HookClock.ElapsedMilliseconds); };
                        timer.Start();
                        var wait = Stopwatch.StartNew();
                        while ((!_hookProbeSeen || _hookAwaitingVerification) && wait.ElapsedMilliseconds < 5000)
                        {
                            Application.DoEvents();
                            Thread.Sleep(5);
                        }
                        Check(_hookGeneration > generation && _hookProbeSeen && !_hookAwaitingVerification,
                            "timer did not restore and verify input without a manual health tick");
                    }
                    finally
                    {
                        timer.Stop();
                        if (_hook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hook);
                        _hook = IntPtr.Zero;
                        _hookProbeSentAt = -1;
                    }
                }
            });
            Test("session recovery waits for an idle enabled switcher", delegate
            {
                try
                {
                    Check(InstallKeyboardHook("session test setup"), "initial install failed");
                    int generation = _hookGeneration;
                    IntPtr ignored;
                    NativeMethods.SendMessageTimeoutW(_msg.Handle, 0x02B1, new IntPtr(3), IntPtr.Zero, 2, 500, out ignored);
                    Check(_hookRecoveryReason == "session change 3", "session notification did not queue recovery");
                    _enabled = false;
                    HookHealthTick(100000);
                    Check(_hookGeneration == generation, "disabled switcher reinstalled a hook");
                    _enabled = true;
                    _session = true;
                    HookHealthTick(100000);
                    Check(_hookGeneration == generation, "active overlay was interrupted");
                    _session = false;
                    _committing = true;
                    HookHealthTick(100000);
                    Check(_hookGeneration == generation, "active commit was interrupted");
                    _committing = false;
                    HookHealthTick(100000);
                    WaitForHookProbe();
                    Check(_hookGeneration == generation + 1 && _hookProbeSeen, "idle session recovery was not verified by Windows input");
                    HookHealthTick(100250);
                    Check(!_hookAwaitingVerification, "verification was not completed");
                    // A failed replacement must not remove a working hook.
                    IntPtr working = _hook;
                    NativeMethods.HookProc workingCallback = _hookProc;
                    try
                    {
                        _hookProc = null;
                        Check(!InstallKeyboardHook("intentional invalid callback"), "invalid callback was accepted");
                    }
                    finally { _hookProc = workingCallback; }
                    Check(_hook == working, "failed replacement discarded the working hook");
                    Check(SendHookProbe(101000), "retained-hook probe blocked");
                    WaitForHookProbe();
                    Check(_hookProbeSeen, "failed replacement broke the old hook");
                }
                finally
                {
                    _hookProc = KbHookProc;
                    if (_hook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                    _hookProbeSentAt = -1;
                    _hookRecoveryReason = null;
                    _enabled = true;
                    _session = _committing = false;
                }
            });
            Test("health logs preserve prior runs and rotate at their bound", delegate
            {
                string previous = _healthLogPath;
                string directory = Path.Combine(Path.GetTempPath(), "AppHopper-health-" + Guid.NewGuid().ToString("N"));
                try
                {
                    _healthLogPath = Path.Combine(directory, "health.log");
                    HealthLog("previous run");
                    HealthLog("next run");
                    Check(FlushHealthLog(2000), "health log writer did not drain");
                    string both = File.ReadAllText(_healthLogPath);
                    Check(both.IndexOf("previous run", StringComparison.Ordinal) >= 0
                        && both.IndexOf("next run", StringComparison.Ordinal) > both.IndexOf("previous run", StringComparison.Ordinal),
                        "health log records were lost or reordered");
                    File.WriteAllText(_healthLogPath, new string('x', (int)MaxHealthLogBytes));
                    HealthLog("after rotation");
                    Check(FlushHealthLog(2000), "health log writer did not drain after rotation");
                    Check(new FileInfo(_healthLogPath + ".1").Length == MaxHealthLogBytes, "previous file not rotated");
                    Check(File.ReadAllText(_healthLogPath).Contains("after rotation"), "new event was lost");
                    File.WriteAllText(_healthLogPath, new string('y', (int)MaxHealthLogBytes));
                    HealthLog("second rotation");
                    Check(FlushHealthLog(2000), "health log writer did not drain after second rotation");
                    Check(File.Exists(_healthLogPath + ".2") && new FileInfo(_healthLogPath).Length < MaxHealthLogBytes,
                        "rotation did not retain bounded history");
                }
                finally
                {
                    _healthLogPath = previous;
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
                }
            });
            Console.WriteLine("failures=" + _testFailures);
            return _testFailures == 0;
        }

        static bool RunIconLatencyTest()
        {
            _testFailures = 0;
            Test("slow new-window icon does not block the switcher", delegate
            {
                string key = "synthetic-slow-icon.exe";
                var finished = new ManualResetEvent(false);
                _iconLoader = delegate(IntPtr hwnd, string exe)
                {
                    Thread.Sleep(250);
                    finished.Set();
                    return (Icon)SystemIcons.Question.Clone();
                };
                try
                {
                    var watch = Stopwatch.StartNew();
                    Icon result = CachedIcon(key, IntPtr.Zero);
                    watch.Stop();
                    Console.WriteLine("icon lookup latency=" + watch.ElapsedMilliseconds + "ms");
                    Check(result != null && watch.ElapsedMilliseconds < 100, "new icon blocked the caller for " + watch.ElapsedMilliseconds + "ms");
                    var wait = Stopwatch.StartNew();
                    while (!_iconCache.ContainsKey(key) && wait.ElapsedMilliseconds < 3000)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    Check(finished.WaitOne(0) && _iconCache.ContainsKey(key), "background icon never reached the cache");
                }
                finally { _iconLoader = GetAppIcon; }
            });
            Console.WriteLine("failures=" + _testFailures);
            return _testFailures == 0;
        }

        static bool RunSelfTests()
        {
            _testFailures = 0;
            Test("update versions compare numerically and reject prerelease tags", delegate
            {
                Check(Updates.ParseVersion("v1.10") > Updates.ParseVersion("1.9.9"), "version comparison was lexical");
                Check(Updates.ParseVersion("v1.3") == Updates.ParseVersion("1.3.0.0"), "equivalent versions differed");
                bool rejected = false;
                try { Updates.ParseVersion("v1.3-rc1"); }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected, "prerelease version accepted");
            });
            Test("update metadata rejects untrusted assets and missing integrity", delegate
            {
                string url = "https://github.com/informalgit/AppHopper/releases/download/v2.0/AppHopper.exe";
                string json = "{\"draft\":false,\"prerelease\":false,\"tag_name\":\"v2.0\",\"assets\":["
                    + "{\"name\":\"AppHopper.exe\",\"size\":71680,\"digest\":\"sha256:" + new string('a', 64)
                    + "\",\"browser_download_url\":\"" + url + "\"}]}";
                foreach (string bad in new string[] {
                    json.Replace(url, "https://example.com/AppHopper.exe"),
                    json.Replace("\"draft\":false", "\"draft\":true"),
                    json.Replace("\"prerelease\":false", "\"prerelease\":true"),
                    json.Replace("sha256:" + new string('a', 64), "sha256:bad"),
                    json.Replace("\"size\":71680", "\"size\":0") })
                {
                    bool rejected = false;
                    try { Updates.ParseRelease(bad); }
                    catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "unsafe release was accepted");
                }
            });
            Test("other applications split windows while the current application keeps only its representative", delegate
            {
                using (var first = new GroupingTestForm())
                using (var second = new GroupingTestForm())
                using (var dialog = new GroupingTestForm())
                {
                    first.SetBounds(40, 40, 200, 100);
                    second.SetBounds(60, 60, 200, 100);
                    dialog.SetBounds(80, 80, 200, 100);
                    first.Show();
                    second.Show();
                    Application.DoEvents();
                    string exe = WindowExe(first.Handle);
                    var entries = EnumerateEntries(IntPtr.Zero, null);
                    AppEntry firstEntry = null, secondEntry = null;
                    int firstCount = 0, secondCount = 0;
                    foreach (var entry in entries)
                    {
                        if (entry.ReprHwnd == first.Handle) { firstEntry = entry; firstCount++; }
                        if (entry.ReprHwnd == second.Handle) { secondEntry = entry; secondCount++; }
                    }
                    Check(firstCount == 1 && secondCount == 1, "another application's main windows did not split");
                    Check(firstEntry != null && secondEntry != null && !firstEntry.OwnEntry && !secondEntry.OwnEntry,
                        "ordinary main windows were marked as owned entries");
                    Check(firstEntry != null && secondEntry != null && firstEntry.Key != secondEntry.Key,
                        "same-exe refresh keys collided");
                    string firstKey = firstEntry == null ? null : firstEntry.Key;
                    string secondKey = secondEntry == null ? null : secondEntry.Key;

                    dialog.Owner = first;
                    dialog.Show();
                    Application.DoEvents();
                    Check(ResolveActivationTarget(first.Handle) == first.Handle,
                        "enabled owner was unexpectedly redirected to a modeless popup");
                    entries = EnumerateEntries(IntPtr.Zero, null);
                    firstCount = secondCount = 0;
                    int dialogCount = 0;
                    bool stableFirstKey = false, stableSecondKey = false;
                    foreach (var entry in entries)
                    {
                        if (entry.ReprHwnd == first.Handle)
                        {
                            firstCount++;
                            stableFirstKey = entry.Key == firstKey;
                        }
                        if (entry.ReprHwnd == second.Handle)
                        {
                            secondCount++;
                            stableSecondKey = entry.Key == secondKey;
                        }
                        if (entry.ReprHwnd == dialog.Handle) dialogCount++;
                    }
                    Check(firstCount == 1 && secondCount == 1 && dialogCount == 0,
                        "a visible owner's popup duplicated its window");
                    Check(stableFirstKey && stableSecondKey, "same-exe window keys changed across refresh enumeration");

                    Check(RepresentativeOf(dialog.Handle) == first.Handle,
                        "owned popup did not normalize to its visible owner");
                    entries = EnumerateEntries(first.Handle, exe);
                    int sameExeCount = 0;
                    bool foundFirst = false, foundSecond = false, foundDialog = false;
                    foreach (var entry in entries)
                        if (entry.Exe == exe)
                        {
                            sameExeCount++;
                            foundFirst |= entry.ReprHwnd == first.Handle;
                            foundSecond |= entry.ReprHwnd == second.Handle;
                            foundDialog |= entry.ReprHwnd == dialog.Handle;
                        }
                    Check(sameExeCount == 1 && foundFirst && !foundSecond && !foundDialog,
                        "current representative was not retained alone");

                    first.Hide();
                    dialog.Show();
                    Application.DoEvents();
                    entries = EnumerateEntries(IntPtr.Zero, null);
                    firstCount = secondCount = dialogCount = 0;
                    AppEntry dialogEntry = null;
                    foreach (var entry in entries)
                    {
                        if (entry.ReprHwnd == first.Handle) firstCount++;
                        if (entry.ReprHwnd == second.Handle) secondCount++;
                        if (entry.ReprHwnd == dialog.Handle) { dialogEntry = entry; dialogCount++; }
                    }
                    Check(firstCount == 0 && secondCount == 1 && dialogCount == 1
                        && dialogEntry != null && dialogEntry.OwnEntry,
                        "hidden owner's eligible popup was lost or duplicated");

                    entries = EnumerateEntries(dialog.Handle, exe);
                    sameExeCount = 0;
                    foundSecond = foundDialog = false;
                    foreach (var entry in entries)
                        if (entry.Exe == exe)
                        {
                            sameExeCount++;
                            foundSecond |= entry.ReprHwnd == second.Handle;
                            foundDialog |= entry.ReprHwnd == dialog.Handle && entry.OwnEntry;
                        }
                    Check(sameExeCount == 1 && foundDialog && !foundSecond,
                        "current owned entry did not exclude its sibling windows");

                    entries = EnumerateEntries(first.Handle, exe);
                    sameExeCount = 0;
                    foreach (var entry in entries)
                        if (entry.Exe == exe) sameExeCount++;
                    Check(sameExeCount == 0, "an ineligible current window or one of its siblings was manufactured");
                }
            });
            Test("owned popup eligibility uses the cached root verdict", delegate
            {
                using (var root = new GroupingTestForm())
                using (var popup = new GroupingTestForm())
                {
                    root.SetBounds(40, 40, 200, 100);
                    popup.SetBounds(80, 80, 200, 100);
                    root.Show();
                    popup.Owner = root;
                    popup.Show();
                    Application.DoEvents();
                    var memo = new Dictionary<IntPtr, string>();
                    // Simulate a previously observed, non-presentable owner:
                    // the current enumeration must reuse that cached verdict.
                    memo[root.Handle] = "invisible";
                    Check(EligibilityMemoized(popup.Handle, memo) == null,
                        "cached non-presentable owner verdict was ignored");
                    memo.Clear();
                    memo[root.Handle] = null;
                    Check(EligibilityMemoized(popup.Handle, memo) == "owned-popup",
                        "cached presentable owner verdict was ignored");
                }
            });
            Test("layout, cropping, paging and ordering", delegate
            {
                NativeMethods.RECT work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
                Logic.OverlayLayout layout = new Logic.OverlayLayout();
                Logic.ComputeLayout(work, 2, 1.0, ref layout);
                // A 2-window cycle must draw a 2-tile bar, never the 6-column
                // maximum with four tiles of empty background either side.
                Check(layout.pageSize == 2 && layout.cols == 2 && layout.rows == 1, "narrow cycle kept the wide panel");

                Logic.ComputeLayout(work, 7, 1.0, ref layout);
                Check(layout.pageSize == 7 && layout.cols == 6 && layout.rows == 2 && layout.rowCount[1] == 1, "paged layout wrong");

                if (Logic.PageStartFor(-1, 7, 6) != 0 || Logic.PageStartFor(5, 7, 6) != 0
                    || Logic.PageStartFor(6, 7, 6) != 6 || Logic.PageStartFor(8, 7, 6) != 6) throw new Exception("paging wrong");

                NativeMethods.RECT crop = Logic.CoverSource(
                    new NativeMethods.RECT { Left = 0, Top = 0, Right = 160, Bottom = 90 },
                    new NativeMethods.RECT { Left = 0, Top = 0, Right = 400, Bottom = 300 });
                Check((crop.Right - crop.Left) * 90 == (crop.Bottom - crop.Top) * 160, "crop changed the source aspect");

                AppEntry pinned = new AppEntry { ReprHwnd = new IntPtr(1), Rank = 20, Topmost = false };
                AppEntry topmost = new AppEntry { ReprHwnd = new IntPtr(2), Rank = 1, Topmost = true };
                Check(Logic.AppSortKey(pinned, new IntPtr(1)) < Logic.AppSortKey(topmost, new IntPtr(1)), "pinned entry did not sort first");
                Check(Logic.AppSortKey(topmost, IntPtr.Zero) > Logic.AppSortKey(pinned, IntPtr.Zero), "topmost entry not demoted");
            });

            Test("a window the switcher activated outranks Z-order for slot 1", delegate
            {
                // Slot 1 must be the window the user just came from. Z-order is
                // only a proxy: activating a shell-hosted UWP frame or hiding
                // our own panel moves windows without a user activation, which
                // is how "Alt+Tab once after Settings -> tern" landed on a third
                // application (reported 2026-11-12). The activation history
                // therefore sorts ahead of both the Z-order rank and the
                // topmost offset.
                AppEntry current = new AppEntry { ReprHwnd = new IntPtr(1), Rank = 0, Mru = 0 };
                AppEntry previous = new AppEntry { ReprHwnd = new IntPtr(2), Rank = 90, Mru = 1, Topmost = false };
                AppEntry zOrderLeader = new AppEntry { ReprHwnd = new IntPtr(3), Rank = 1, Topmost = false };
                AppEntry topmost = new AppEntry { ReprHwnd = new IntPtr(4), Rank = 0, Topmost = true };
                Check(Logic.AppSortKey(current, current.ReprHwnd) < Logic.AppSortKey(previous, current.ReprHwnd),
                    "the pinned window must still sort first");
                Check(Logic.AppSortKey(previous, current.ReprHwnd) < Logic.AppSortKey(zOrderLeader, current.ReprHwnd),
                    "the previous window must outrank a higher Z-order window");
                Check(Logic.AppSortKey(previous, current.ReprHwnd) < Logic.AppSortKey(topmost, current.ReprHwnd),
                    "the previous window must outrank the topmost offset");
                Check(Logic.AppSortKey(new AppEntry { ReprHwnd = new IntPtr(5), Rank = 0, Topmost = true }, current.ReprHwnd)
                    > Logic.AppSortKey(new AppEntry { ReprHwnd = new IntPtr(6), Rank = 999, Topmost = false }, current.ReprHwnd),
                    "without activation history the Z-order/topmost rule must be unchanged");
            });

            Test("activation history records exactly the hand-over", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                try
                {
                    using (var left = new GroupingTestForm())
                    using (var entered = new GroupingTestForm())
                    {
                        left.Show(); entered.Show(); Application.DoEvents();
                        _mru.Clear();
                        _observedForeground = new ForegroundWindow();
                        SyncForegroundMru(left.Handle);
                        RememberActivation(left.Handle, entered.Handle);
                        Check(_mru.Count == 2, "the hand-over did not record both windows");
                        Check(_mru[0].Hwnd == RepresentativeOf(entered.Handle), "the window entered is not first");
                        Check(_mru[1].Hwnd == RepresentativeOf(left.Handle), "the window left behind is not second");
                        RememberActivation(left.Handle, entered.Handle);
                        Check(_mru.Count == 2, "repeating the same hand-over duplicated history entries");
                        SyncForegroundMru(entered.Handle);
                        Check(_mru.Count == 2 && _mru[0].Hwnd == RepresentativeOf(entered.Handle),
                            "history was dropped although it still started at the foreground window");
                        SyncForegroundMru(left.Handle);
                        Check(_mru.Count == 2 && _mru[0].Hwnd == RepresentativeOf(left.Handle)
                            && _mru[1].Hwnd == RepresentativeOf(entered.Handle),
                            "a mouse-driven foreground change lost the previous window");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved; }
            });

            Test("foreground history preserves rapid switches and ignores brief round trips", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                try
                {
                    var first = new ForegroundWindow { Hwnd = new IntPtr(1), Pid = 1, Thread = 1, Tick = 100 };
                    var second = new ForegroundWindow { Hwnd = new IntPtr(2), Pid = 2, Thread = 2, Tick = 150 };
                    var third = new ForegroundWindow { Hwnd = new IntPtr(3), Pid = 3, Thread = 3, Tick = 200 };
                    _mru.Clear();
                    _observedForeground = first;
                    ObserveForeground(second);
                    ObserveForeground(third);
                    Check(_mru.Count == 2 && _mru[0].Hwnd == second.Hwnd,
                        "a rapid switch through a third window lost the previous selection");

                    _mru.Clear();
                    _observedForeground = first;
                    ObserveForeground(second);
                    first.Tick = 200;
                    ObserveForeground(first);
                    Check(_mru.Count == 1 && _mru[0].Hwnd == first.Hwnd,
                        "a brief return to the same window recorded the interruption");

                    _mru.Clear();
                    _observedForeground = first;
                    second.Tick = 250;
                    ObserveForeground(second);
                    first.Tick = 1500;
                    ObserveForeground(first);
                    Check(_mru.Count == 2 && _mru[0].Hwnd == second.Hwnd,
                        "a longer real stay was discarded when its events were processed together");
                }
                finally { _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved; }
            });

            Test("activation history stays bounded", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                try
                {
                    using (var newest = new GroupingTestForm())
                    {
                        newest.Show(); Application.DoEvents();
                        _mru.Clear();
                        // Filler handles are deliberately not windows: PushMru
                        // must still keep the list bounded and put the real
                        // window at the head.
                        for (int i = 0; i < MruLimit + 5; i++) _mru.Add(new ForegroundWindow { Hwnd = new IntPtr(0x1000 + i) });
                        PushMru(CaptureForeground(newest.Handle, 100), 100);
                        Check(_mru.Count == MruLimit, "history grew past its bound: " + _mru.Count);
                        Check(_mru[0].Hwnd == RepresentativeOf(newest.Handle), "the newest window is not at the head");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved; }
            });

            Test("a rapid return through a selectable window keeps it next in the cycle", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var observed = _observedForeground;
                bool hadWatermark = _hasForegroundWatermark;
                try
                {
                    using (var a = new GroupingTestForm())
                    using (var b = new GroupingTestForm())
                    {
                        a.Show(); b.Show(); Application.DoEvents();
                        _mru.Clear();
                        _hasForegroundWatermark = false;
                        _observedForeground = CaptureForeground(a.Handle, 100);
                        Check(AltTabIneligibilityReason(b.Handle) == null, "fixture is not selectable");
                        HandleForegroundEvent(b.Handle, 150, 200, false);
                        HandleForegroundEvent(a.Handle, 200, 200, false);
                        var prior = new AppEntry { ReprHwnd = b.Handle };
                        RankForegroundHistory(new List<AppEntry> { prior });
                        Check(prior.Mru == 0, "the last used window fell back to Z-order after a rapid return");
                    }
                }
                finally
                {
                    _mru.Clear(); _mru.AddRange(saved);
                    _observedForeground = observed;
                    _hasForegroundWatermark = hadWatermark;
                }
            });

            Test("first Alt+Tab after an unobserved click selects the new window ahead of stale history", delegate
            {
                var pinned = new AppEntry { ReprHwnd = new IntPtr(1), Rank = 10, Mru = 0 };
                var justOpened = new AppEntry { ReprHwnd = new IntPtr(2), Rank = 14 };
                var older = new AppEntry { ReprHwnd = new IntPtr(3), Rank = 17, Mru = 1 };
                var alwaysOnTop = new AppEntry { ReprHwnd = new IntPtr(4), Rank = 1, Topmost = true };
                var entries = new List<AppEntry> { alwaysOnTop, pinned, justOpened, older };

                bool hasPin = SortSessionEntries(pinned.ReprHwnd, entries, false);
                Check(entries[Logic.InitialIndex(entries.Count, false, hasPin)] == justOpened,
                    "stale history hid the newly opened window behind an older target");

                hasPin = SortSessionEntries(pinned.ReprHwnd, entries, true);
                Check(entries[Logic.InitialIndex(entries.Count, false, hasPin)] == older,
                    "Z-order displaced a known previous foreground window");

                justOpened.Rank = pinned.Rank - 1;
                hasPin = SortSessionEntries(pinned.ReprHwnd, entries, false);
                Check(entries[Logic.InitialIndex(entries.Count, false, hasPin)] == older,
                    "a window above the foreground displaced a known target");
            });

            Test("unobserved Z-order fallback ignores windows above current and recovers prior MRU window", delegate
            {
                var pinned = new AppEntry { ReprHwnd = new IntPtr(1), Rank = 10, Mru = 0 };
                var above = new AppEntry { ReprHwnd = new IntPtr(2), Rank = 4 };
                var realPrev = new AppEntry { ReprHwnd = new IntPtr(3), Rank = 12, Mru = 3 };
                var stale = new AppEntry { ReprHwnd = new IntPtr(4), Rank = 20, Mru = 1 };
                var entries = new List<AppEntry> { above, pinned, realPrev, stale };

                bool hasPin = SortSessionEntries(pinned.ReprHwnd, entries, false);
                Check(entries[Logic.InitialIndex(entries.Count, false, hasPin)] == realPrev,
                    "unobserved Z-order fallback did not recover the window behind current");
            });

            Test("ineligible foreground events do not pollute MRU or overwrite last eligible window", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var observed = _observedForeground;
                bool hadWatermark = _hasForegroundWatermark;
                try
                {
                    using (var a = new GroupingTestForm())
                    using (var b = new GroupingTestForm())
                    using (var hidden = new GroupingTestForm())
                    {
                        a.SetBounds(40, 40, 200, 100);
                        b.SetBounds(60, 60, 200, 100);
                        hidden.SetBounds(80, 80, 200, 100);
                        a.Show(); b.Show();
                        Application.DoEvents();
                        IntPtr hiddenHwnd = hidden.Handle;
                        GC.KeepAlive(hiddenHwnd);
                        Check(AltTabIneligibilityReason(hiddenHwnd) != null, "hidden fixture is unexpectedly eligible");

                        _mru.Clear();
                        _observedForeground = new ForegroundWindow();
                        _hasForegroundWatermark = false;

                        HandleForegroundEvent(a.Handle, 100, 100, false);
                        HandleForegroundEvent(hiddenHwnd, 200, 200, false);
                        HandleForegroundEvent(hiddenHwnd, 900, 900, false);
                        Check(_observedForeground.Hwnd == RepresentativeOf(a.Handle),
                            "ineligible foreground event overwrote last eligible window");
                        Check(!_mru.Exists(e => e.Hwnd == hiddenHwnd),
                            "ineligible window entered MRU");

                        HandleForegroundEvent(b.Handle, 1000, 1000, false);
                        Check(_observedForeground.Hwnd == RepresentativeOf(b.Handle),
                            "eligible foreground event did not update observed foreground");
                        Check(_mru.Count > 0 && _mru[0].Hwnd == RepresentativeOf(a.Handle),
                            "previous eligible window was not pushed to MRU head");

                        SyncForegroundMru(hiddenHwnd);
                        Check(_observedForeground.Hwnd == RepresentativeOf(b.Handle)
                            && _mru.Count > 0 && _mru[0].Hwnd == RepresentativeOf(b.Handle)
                            && !_mru.Exists(e => e.Hwnd == hiddenHwnd),
                            "SyncForegroundMru polluted MRU with an ineligible window");
                    }
                }
                finally
                {
                    _mru.Clear(); _mru.AddRange(saved);
                    _observedForeground = observed;
                    _hasForegroundWatermark = hadWatermark;
                }
            });

            Test("rank history normalizes live owned popup handle to its root window", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                try
                {
                    using (var root = new GroupingTestForm())
                    using (var popup = new GroupingTestForm())
                    {
                        root.SetBounds(40, 40, 200, 100);
                        popup.SetBounds(80, 80, 200, 100);
                        root.Show();
                        popup.Owner = root;
                        popup.Show();
                        Application.DoEvents();
                        _mru.Clear();
                        _mru.Add(CaptureForeground(popup.Handle, 100));
                        var entry = new AppEntry { ReprHwnd = root.Handle };
                        RankForegroundHistory(new List<AppEntry> { entry });
                        Check(entry.Mru == 0, "owned popup history handle did not match its root window");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); }
            });

            Test("shell desktop window is recognized so Explorer windows are not suppressed", delegate
            {
                using (var normal = new GroupingTestForm())
                {
                    normal.Show();
                    Application.DoEvents();
                    Check(IsShellDesktopOrTaskbar(NativeMethods.GetDesktopWindow()),
                        "desktop window was not recognized as shell desktop/taskbar");
                    Check(!IsShellDesktopOrTaskbar(normal.Handle),
                        "normal window was misclassified as shell desktop/taskbar");
                }
            });

            Test("activation history compares normalized windows", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                try
                {
                    using (var root = new GroupingTestForm())
                    using (var popup = new GroupingTestForm())
                    {
                        root.Show(); popup.Owner = root; popup.Show(); Application.DoEvents();
                        // The owner-chain walk collapses an owned popup and its
                        // root onto one representative (whichever the chain
                        // ends at); the reset compares exactly that.
                        IntPtr head = RepresentativeOf(root.Handle);
                        Check(head == RepresentativeOf(popup.Handle),
                            "an owner-chain pair normalized to two different windows: 0x"
                            + head.ToInt64().ToString("X") + " vs 0x"
                            + RepresentativeOf(popup.Handle).ToInt64().ToString("X"));
                        _mru.Clear();
                        _observedForeground = new ForegroundWindow();
                        SyncForegroundMru(head);
                        SyncForegroundMru(RepresentativeOf(popup.Handle));
                        Check(_mru.Count == 1 && _mru[0].Hwnd == head,
                            "an owned popup cleared a history that still described the same window");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved; }
            });

            Test("recycled UWP frame inherits dead history slot uniquely", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                try
                {
                    using (var live = new GroupingTestForm())
                    {
                        live.Show(); Application.DoEvents();
                        var liveEntry = CaptureForeground(live.Handle, 100);

                        _mru.Clear();
                        _mru.Add(new ForegroundWindow { Hwnd = new IntPtr(0xDEAD), Pid = 111, Thread = 222, AppId = "App!WinOTP", Tick = 90 });
                        var recycled = new AppEntry { ReprHwnd = new IntPtr(0x2222), Key = "uwp-new" };
                        var unrelated = new AppEntry { ReprHwnd = live.Handle, Key = "live" };
                        var order = new List<AppEntry> { recycled, unrelated };
                        RankForegroundHistory(order, h => h == recycled.ReprHwnd ? "App!WinOTP" : null);
                        Check(recycled.Mru == 0, "recycled UWP frame did not inherit the dead history slot");
                        Check(unrelated.Mru == -1, "unrelated window matched the dead UWP identity");

                        // Live exact match outranks repaired slot when placed ahead in history.
                        recycled.Mru = -1;
                        _mru.Insert(0, liveEntry);
                        RankForegroundHistory(order, h => h == recycled.ReprHwnd ? "App!WinOTP" : null);
                        Check(unrelated.Mru == 0 && recycled.Mru == 1, "live handle did not keep priority over recycled repair");

                        // Ambiguous multi-window UWP app must not guess a slot.
                        var secondView = new AppEntry { ReprHwnd = new IntPtr(0x3333), Key = "uwp-second" };
                        recycled.Mru = -1; unrelated.Mru = -1;
                        var multi = new List<AppEntry> { recycled, secondView };
                        RankForegroundHistory(multi, h => (h == recycled.ReprHwnd || h == secondView.ReprHwnd) ? "App!WinOTP" : null);
                        Check(recycled.Mru == -1 && secondView.Mru == -1, "ambiguous UWP app ID claimed a slot");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); }
            });

            Test("recent foreground cloak exemption expires and respects identity", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                try
                {
                    using (var live = new GroupingTestForm())
                    {
                        live.Show(); Application.DoEvents();
                        var liveEntry = CaptureForeground(live.Handle, 1000);
                        liveEntry.AppId = "App!Live";

                        _mru.Clear();
                        _observedForeground = liveEntry;
                        Check(WasRecentlyForeground(live.Handle, 1200, h => null),
                            "current foreground was not exempt");
                        Check(!WasRecentlyForeground(new IntPtr(0x9999), 1200, h => "App!Live"),
                            "another window of a live UWP app was wrongly exempt");

                        _observedForeground = new ForegroundWindow { Hwnd = new IntPtr(0xDEAD1), Pid = 1, Thread = 1, AppId = "App!Dead", Tick = 1000 };
                        Check(WasRecentlyForeground(new IntPtr(0x8888), 2000, h => h == (IntPtr)0x8888 ? "App!Dead" : null),
                            "recycled frame of recently foreground UWP was not exempt");
                        Check(!WasRecentlyForeground(new IntPtr(0x8888), 1000 + RecentlyForegroundMs, h => "App!Dead"),
                            "expired UWP entry stayed exempt");

                        _observedForeground = new ForegroundWindow();
                        _mru.Add(new ForegroundWindow { Hwnd = live.Handle, Pid = liveEntry.Pid, Thread = liveEntry.Thread, Tick = 1000 });
                        Check(WasRecentlyForeground(live.Handle, 1000 + RecentlyForegroundMs - 1, h => null),
                            "fresh MRU window was not exempt");
                        Check(!WasRecentlyForeground(live.Handle, 1000 + RecentlyForegroundMs, h => null),
                            "expired MRU window stayed exempt");
                    }
                }
                finally { _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved; }
            });

            Test("foreground event watermark drops stale post-handoff callbacks", delegate
            {
                var saved = new List<ForegroundWindow>(_mru);
                var savedObserved = _observedForeground;
                var savedSession = _session;
                var savedCommitting = _committing;
                var savedIgnore = _ignoreForegroundThrough;
                var savedHasWatermark = _hasForegroundWatermark;
                try
                {
                    using (var a = new GroupingTestForm())
                    using (var b = new GroupingTestForm())
                    {
                        a.Show(); b.Show(); Application.DoEvents();
                        _mru.Clear();
                        _session = false;
                        _committing = true;
                        _observedForeground = CaptureForeground(a.Handle, 100);
                        _ignoreForegroundThrough = 500;
                        _hasForegroundWatermark = true;
                        HandleForegroundEvent(b.Handle, 600, 600, false);
                        Check(_observedForeground.Hwnd == a.Handle, "callback mutated history while committing");

                        _committing = false;
                        HandleForegroundEvent(b.Handle, 500, 510, false);
                        Check(_observedForeground.Hwnd == a.Handle && _hasForegroundWatermark,
                            "stale event at or before watermark was not dropped");

                        HandleForegroundEvent(b.Handle, 501, 510, false);
                        Check(_observedForeground.Hwnd == RepresentativeOf(b.Handle) && !_hasForegroundWatermark,
                            "post-watermark event was dropped or left watermark armed");

                        // After 24.85 days (> 2^31 ms), signed subtraction flips sign;
                        // expiry must disarm the watermark before comparing timestamps.
                        _hasForegroundWatermark = true;
                        _ignoreForegroundThrough = 500;
                        uint wrappedNow = unchecked(500u + 0x80000000u);
                        HandleForegroundEvent(a.Handle, wrappedNow, wrappedNow, false);
                        Check(_observedForeground.Hwnd == RepresentativeOf(a.Handle) && !_hasForegroundWatermark,
                            "watermark stayed armed past wraparound window");

                        _session = true;
                        HandleForegroundEvent(b.Handle, wrappedNow + 100, wrappedNow + 100, false);
                        Check(_observedForeground.Hwnd == RepresentativeOf(b.Handle),
                            "a new window focused during the visible overlay was discarded from the next session's history");
                        Check(SyncForegroundMru(RepresentativeOf(b.Handle)), "an observed foreground was treated as a gap");
                        Check(!SyncForegroundMru(RepresentativeOf(a.Handle)) && !SyncForegroundMru(RepresentativeOf(a.Handle)),
                            "polling alone masked the same gap on a later Alt+Tab");
                        HandleForegroundEvent(a.Handle, CurrentTick(), false);
                        Check(SyncForegroundMru(RepresentativeOf(a.Handle)), "a late notification did not reconcile the gap");
                    }
                }
                finally
                {
                    _mru.Clear(); _mru.AddRange(saved); _observedForeground = savedObserved;
                    _session = savedSession; _committing = savedCommitting;
                    _ignoreForegroundThrough = savedIgnore; _hasForegroundWatermark = savedHasWatermark;
                }
            });

            Test("foreground normalization handles hidden owner with visible popup", delegate
            {
                using (var owner = new GroupingTestForm())
                using (var popup = new GroupingTestForm())
                {
                    owner.Show();
                    popup.Owner = owner;
                    popup.Show();
                    Application.DoEvents();
                    owner.Hide();
                    Application.DoEvents();
                    IntPtr normalized = NormalizeForeground(popup.Handle);
                    Check(normalized == popup.Handle,
                        "hidden owner + visible popup normalized to 0x" + normalized.ToInt64().ToString("X"));
                }
            });

            Test("the opening slot follows direction and pin state", delegate
            {
                Check(Logic.InitialIndex(4, false, true) == 1, "forward cycling did not open on slot 1");
                Check(Logic.InitialIndex(4, true, true) == 3, "reverse cycling did not open on the last slot");
                Check(Logic.InitialIndex(4, false, false) == 0, "an unidentified foreground did not open on slot 0");
                Check(Logic.InitialIndex(1, false, true) == 0, "a one-app cycle did not preselect its only entry");
            });

            Test("a non-card foreground pins the application root", delegate
            {
                using (var root = new GroupingTestForm())
                using (var dialog = new GroupingTestForm())
                {
                    root.Show(); dialog.Show(); Application.DoEvents();
                    dialog.Owner = root;
                    Application.DoEvents();
                    Check(AltTabIneligibilityReason(dialog.Handle) == "owned-popup",
                        "the fixture dialog is not excluded as an owned popup: " + AltTabIneligibilityReason(dialog.Handle));
                    Check(EntryHandleForForeground(dialog.Handle) == root.Handle,
                        "slot 0 was pinned to the dialog instead of the application root: 0x"
                        + EntryHandleForForeground(dialog.Handle).ToInt64().ToString("X"));
                    Check(EntryHandleForForeground(root.Handle) == root.Handle,
                        "a presentable window was not used as its own slot-0 handle");
                }
            });

            Test("panel is centred on the monitor the source window is on", delegate
            {
                // A second monitor offset from the origin: the bar must land
                // inside THAT monitor's work area, not on the primary one.
                NativeMethods.RECT secondary = new NativeMethods.RECT { Left = 1920, Top = -200, Right = 1920 + 2560, Bottom = -200 + 1440 };
                Logic.OverlayLayout layout = new Logic.OverlayLayout();
                Logic.ComputeLayout(secondary, 5, 1.0, ref layout);
                Check(layout.panelX >= secondary.Left && layout.panelX + layout.panelW <= secondary.Right, "panel left the source monitor");
                Check(layout.panelY >= secondary.Top && layout.panelY + layout.panelH <= secondary.Bottom, "panel left the source monitor");
                Check(layout.panelX > 0 && layout.panelY > 0, "panel fell back to the primary monitor");
            });

            Test("panel fits narrow and short work areas", delegate
            {
                var areas = new NativeMethods.RECT[] {
                    new NativeMethods.RECT { Left = 100, Top = -200, Right = 740, Bottom = 700 },
                    new NativeMethods.RECT { Left = 0, Top = 0, Right = 320, Bottom = 900 },
                    new NativeMethods.RECT { Left = 1920, Top = -200, Right = 3840, Bottom = 40 }
                };
                double[] scales = { 2.0, 1.0, 1.0 };
                for (int i = 0; i < areas.Length; i++)
                foreach (int count in new int[] { 1, 2, 7, 20 })
                {
                    Logic.OverlayLayout layout = new Logic.OverlayLayout();
                    Logic.ComputeLayout(areas[i], count, scales[i], ref layout);
                    Check(layout.panelX >= areas[i].Left && layout.panelY >= areas[i].Top
                        && layout.panelX + layout.panelW <= areas[i].Right
                        && layout.panelY + layout.panelH <= areas[i].Bottom, "panel left work area");
                    Check(layout.tileW > 0 && layout.tileH > 0 && layout.scale > 0
                        && layout.scale <= scales[i], "invalid fitted tile or scale");
                }
            });

            Test("a single entry never draws a second tile of background", delegate
            {
                Logic.OverlayLayout layout = new Logic.OverlayLayout();
                Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 1, 1.0, ref layout);
                Check(layout.cols == 1 && layout.rows == 1, "one app reserved more than one slot");
                Check(layout.panelW == 2 * layout.pad + layout.tileW, "panel wider than its only tile");
            });

            Test("a one-app cycle preselects its only entry", delegate
            {
                // The single entry is the app the user is already in; releasing
                // Alt must not advance past it. The old start index was 1 for a
                // pinned cycle, which is out of range once only one app is left.
                Check(Logic.InitialIndex(1, false, true) == 0, "one-app cycle selected an app it does not have");
                Check(Logic.InitialIndex(1, false, false) == 0, "unpinned one-app cycle started elsewhere");
                Check(Logic.InitialIndex(1, true, true) == 0, "reverse one-app cycle started elsewhere");
                Check(Logic.InitialIndex(2, false, true) == 1, "two-app cycle no longer starts on the next app");
                Check(Logic.InitialIndex(2, false, false) == 0, "unpinned two-app cycle skipped slot 0");
                Check(Logic.InitialIndex(3, true, true) == 2, "reverse cycle no longer starts at the last app");
            });

            Test("sensitive fields are redacted unless verbose", delegate
            {
                bool previous = _logVerbose;
                try
                {
                    _logVerbose = false;
                    string plain = CaptureLog(delegate { Log("title=" + LogText("private document")); });
                    Check(!plain.Contains("private document") && plain.Contains("<redacted>"), "private field leaked");
                    _logVerbose = true;
                    string verbose = CaptureLog(delegate { Log("title=" + LogText("secret\r\ninjected")); });
                    Check(verbose.Contains("secret\\r\\ninjected"), "verbose title not escaped");
                    Check(verbose.Split(new string[] { Environment.NewLine }, StringSplitOptions.None).Length == 2, "title forged another log record");
                }
                finally { _logVerbose = previous; }
            });

            Test("plain runs log no per-window enumeration detail", delegate
            {
                // The skip lines fire for every top-level window on the
                // machine on every Alt+Tab, and each one was a flushed disk
                // write. They must therefore only appear under --log-verbose.
                bool previous = _logVerbose;
                try
                {
                    _logVerbose = false;
                    string plain = CaptureLog(delegate { EnumerateEntries(IntPtr.Zero, null); });
                    Check(!plain.Contains("  skip 0x"), "plain run logged per-window skip detail");
                    _logVerbose = true;
                    string verbose = CaptureLog(delegate { EnumerateEntries(IntPtr.Zero, null); });
                    Check(verbose.Contains("  skip 0x"), "verbose run lost the enumeration detail");
                }
                finally { _logVerbose = previous; }
            });

            Test("the 8 MiB log cap holds at its exact boundary", delegate
            {
                const int cap = 8 * 1024 * 1024;
                int overhead = Encoding.UTF8.GetByteCount(DateTime.Now.ToString("HH:mm:ss.fff ") + Environment.NewLine);
                string output = CaptureLog(delegate
                {
                    Log(new string('x', cap - overhead));
                    Log("overflow");
                });
                Check(Encoding.UTF8.GetByteCount(output) == cap && !output.Contains("overflow"), "byte cap violated at exact boundary");
            });

            Test("multibyte records respect the byte cap", delegate
            {
                const int cap = 8 * 1024 * 1024;
                int overhead = Encoding.UTF8.GetByteCount(DateTime.Now.ToString("HH:mm:ss.fff ") + Environment.NewLine);
                string output = CaptureLog(delegate
                {
                    Log(new string('x', cap - overhead * 2 - 2));
                    Log(new string('\u6d4b', 9));
                    Log("ok");
                });
                Check(Encoding.UTF8.GetByteCount(output) <= cap && !output.Contains("\u6d4b") && output.Contains("ok"), "UTF-8 overflow or later record lost");
            });

            Test("a failed log stream stops writing without duplicating records", delegate
            {
                string path = Path.GetTempFileName();
                StreamWriter writer = null;
                try
                {
                    writer = new StreamWriter(path, false, new UTF8Encoding(false));
                    _log = writer; _logBytes = 0;
                    Log("retained-record");
                    writer.BaseStream.Dispose();
                    string before = File.ReadAllText(path);
                    Log("failed-record");
                    Check(_log == null, "failed writer still active");
                    Log("later-record");
                    Check(File.ReadAllText(path) == before && before.Contains("retained-record"), "failure duplicated the last persisted record");
                }
                finally
                {
                    _log = null;
                    if (writer != null) { try { writer.Dispose(); } catch (ObjectDisposedException) { } }
                    File.Delete(path);
                }
            });


            Test("portable update locks verified bytes through launch", delegate
            {
                string path = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(path, "verified candidate");
                    string digest = Updates.HashFile(path);
                    using (var locked = Updates.LockVerifiedExecutable(path, digest))
                    {
                        bool writeBlocked = false, deleteBlocked = false;
                        try { File.WriteAllText(path, "tampered"); } catch (IOException) { writeBlocked = true; }
                        try { File.Delete(path); } catch (IOException) { deleteBlocked = true; }
                        Check(writeBlocked && deleteBlocked, "verified candidate can be changed during launch");
                    }
                    File.WriteAllText(path, "tampered");
                    bool rejected = false;
                    try { using (Updates.LockVerifiedExecutable(path, digest)) { } }
                    catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "tampered executable accepted");
                    File.Delete(path); // A failed verification must release its handle.
                }
                finally { if (File.Exists(path)) File.Delete(path); }
            });

            Test("update staging ACL permits only trusted mutation", delegate
            {
                Check(HasProtectedAcl(TestAcl("S-1-5-32-544", null)), "admin ACL rejected");
                Check(!HasProtectedAcl(TestAcl("S-1-5-32-544", "S-1-5-32-545")), "Users write accepted");
                Check(!HasProtectedAcl(TestAcl("S-1-5-32-544", "S-1-1-0")), "Everyone write accepted");
                Check(!HasProtectedAcl(TestAcl("S-1-5-32-545", null)), "untrusted owner accepted");
                foreach (string rights in new string[] { "GW", "GA" })
                {
                    var security = new FileSecurity();
                    security.SetSecurityDescriptorSddlForm("O:BAG:BAD:(A;;FA;;;BA)(A;;" + rights + ";;;BU)");
                    Check(!HasProtectedAcl(security), "untrusted " + rights + " accepted");
                }
            });

            Test("autostart state rejects another executable, user or non-elevated task", delegate
            {
                string path = Path.Combine(Path.GetTempPath(), "App & Hopper", "AppHopper.exe");
                const string sid = "S-1-5-21-1-2-3-1001";
                string xml = StartupTask.Xml(path, sid);
                Check(StartupTask.Matches(xml, path, sid), "portable task was not recognized");
                Check(!StartupTask.Matches(xml, path + ".other", sid), "other executable was recognized");
                Check(!StartupTask.Matches(xml, path, sid + "0"), "other user was recognized");
                Check(!StartupTask.Matches(xml.Replace("HighestAvailable", "LeastPrivilege"), path, sid),
                    "non-elevated task was recognized");
                Check(!StartupTask.Matches(xml.Replace("<Enabled>true</Enabled>", "<Enabled>false</Enabled>"), path, sid),
                    "disabled task was recognized");
                Check(!StartupTask.Matches(xml.Replace("LogonTrigger", "BootTrigger"), path, sid),
                    "non-logon trigger was recognized");
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    string currentSid = identity.User.Value;
                    string normalized = StartupTask.Xml(path, currentSid).Replace(
                        "<UserId>" + currentSid + "</UserId>",
                        "<UserId>" + System.Security.SecurityElement.Escape(identity.Name) + "</UserId>");
                    Check(StartupTask.Matches(normalized, path, currentSid),
                        "scheduler's account-name normalization lost the enabled state");
                }
            });

            Test("tab capture requires alt without ctrl or win", delegate
            {
                Check(Logic.ShouldCaptureTab(true, false, false), "plain Alt+Tab not captured");
                Check(!Logic.ShouldCaptureTab(false, false, false), "plain Tab captured");
                Check(!Logic.ShouldCaptureTab(true, true, false), "Ctrl+Alt+Tab captured");
                Check(!Logic.ShouldCaptureTab(true, false, true), "Win+Tab captured");
                Check(!Logic.ShouldCaptureTab(true, true, true), "Ctrl+Win+Tab captured");
            });

            Test("icon cache evicts beyond the entry cap", delegate
            {
                var savedCache = _iconCache;
                var savedOrder = new Queue<string>(_iconCacheOrder);
                try
                {
                    _iconCache = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
                    _iconCacheOrder.Clear();
                    for (int i = 0; i < MaxIconCacheEntries + 64; i++)
                    {
                        string exe = "test" + i + ".exe";
                        _iconCache[exe] = (Icon)SystemIcons.Application.Clone();
                        _iconCacheOrder.Enqueue(exe);
                    }
                    TrimIconCache();
                    Check(_iconCache.Count <= MaxIconCacheEntries,
                        "icon cache grew past cap: " + _iconCache.Count);
                    foreach (var icon in _iconCache.Values)
                        try { icon.Dispose(); } catch { }
                }
                finally
                {
                    _iconCache = savedCache;
                    _iconCacheOrder.Clear();
                    foreach (string key in savedOrder) _iconCacheOrder.Enqueue(key);
                }
            });

            Test("native replay preserves the physical modifiers", delegate
            {
                foreach (bool addAlt in new bool[] { false, true })
                foreach (bool addShift in new bool[] { false, true })
                {
                    NativeMethods.INPUT[] inputs = NativeTabInputs(addAlt, addShift);
                    for (int sent = 0; sent <= inputs.Length; sent++)
                    {
                        var held = new bool[256];
                        held[NativeMethods.VK_MENU] = !addAlt;
                        held[NativeMethods.VK_SHIFT] = !addShift;
                        HeldKeys(inputs, sent, held);
                        NativeMethods.INPUT[] recovery = ReplayReleases(inputs, (uint)sent);
                        if (recovery != null) HeldKeys(recovery, recovery.Length, held);
                        Check(!held[NativeMethods.VK_TAB]
                            && held[NativeMethods.VK_MENU] == !addAlt
                            && held[NativeMethods.VK_SHIFT] == !addShift,
                            "replay prefix " + sent + " left a synthetic key held or released a physical modifier");
                    }
                }
            });

            Test("hook routing: failures, repeats, modifiers and replay tags", delegate
            {
                bool session = _session, enabled = _enabled, committing = _committing;
                MsgForm previousMsg = _msg;
                try
                {
                    // A Tab the app cannot post must reach the system and must
                    // not latch: the switcher never took it over.
                    _msg = null; _session = false; _enabled = true; _committing = false; _tabHookDown = false;
                    Check(!Swallowed(Hook(NativeMethods.VK_TAB, 0x20, IntPtr.Zero)), "an unpostable Alt+Tab was swallowed");
                    Check(!_tabHookDown, "an unpostable Alt+Tab was latched as consumed");
                    Check(!Swallowed(Hook(NativeMethods.VK_TAB, NativeMethods.LLKHF_UP, IntPtr.Zero)), "its release was swallowed");
                    Check(!_tabHookDown && !_tabPassedDown, "the Tab latches survived its release");

                    // A Tab we latched must have its release consumed too, or
                    // the system keeps Tab logically held after the overlay.
                    _tabHookDown = true; _tabPassedDown = false; _enabled = false;
                    Check(Swallowed(Hook(NativeMethods.VK_TAB, NativeMethods.LLKHF_UP, IntPtr.Zero)), "a latched Tab release was not swallowed");
                    Check(!_tabHookDown && !_tabPassedDown, "Tab latches survived the release");

                    // A repeat that reached the system must still clear the
                    // latch when its release arrives (mixed disposition).
                    _tabHookDown = true; _tabPassedDown = false;
                    Check(!Swallowed(Hook(NativeMethods.VK_TAB, 0, IntPtr.Zero)), "a forwarded auto-repeat was swallowed");
                    Check(_tabPassedDown, "the forwarded repeat was not recorded");
                    Check(!Swallowed(Hook(NativeMethods.VK_TAB, NativeMethods.LLKHF_UP, IntPtr.Zero)), "the forwarded repeat's release was swallowed");
                    Check(!_tabHookDown && !_tabPassedDown, "Tab latches survived a mixed-disposition release");
                    _enabled = true;

                    // Our own replayed input must not re-enter the switcher:
                    // it is passed straight through, latch untouched.
                    _tabHookDown = true;
                    Check(!Swallowed(Hook(NativeMethods.VK_TAB, NativeMethods.LLKHF_UP, new IntPtr(unchecked((int)ReplayInputTag.ToUInt64())))), "our replay was swallowed");
                    Check(_tabHookDown, "replay cleared the physical Tab latch");
                    _tabHookDown = false;

                    // Alt releases always reach the foreground app, so it sees
                    // a clean release; the commit is posted, not swallowed.
                    _session = true;
                    foreach (uint vk in new uint[] { NativeMethods.VK_MENU, NativeMethods.VK_LMENU, NativeMethods.VK_RMENU })
                        Check(!Swallowed(Hook(vk, NativeMethods.LLKHF_UP, IntPtr.Zero)), "an Alt release " + vk + " was swallowed");

                    // A Tab during a commit is swallowed and queued for replay,
                    // never leaked to the native switcher.
                    _committing = true;
                    Check(Swallowed(Hook(NativeMethods.VK_TAB, 0x20, IntPtr.Zero)), "Alt+Tab leaked to the system during a commit");
                    Check(_tabHookDown, "the queued commit-time Tab was not latched");
                    Check(_pendingStart, "the commit-time Tab was not queued for replay");
                    _pendingStart = false; _tabHookDown = false; _tabPassedDown = false;
                    _enabled = true;
                }
                finally
                {
                    _session = session; _enabled = enabled; _committing = committing;
                    _tabHookDown = false; _msg = previousMsg;
                    _pendingStart = false; _pendingReverse = false;
                }
            });


            Test("activation notification survives a blocked and a dead target", delegate
            {
                // WM_NULL to our own message window is the same cross-thread
                // barrier the session claim uses, without a second process.
                IntPtr hwnd = _msg != null && _msg.IsHandleCreated ? _msg.Handle : IntPtr.Zero;
                Check(hwnd != IntPtr.Zero, "no message window to synchronize with");
                Check(WaitForForegroundNotification(hwnd, 1000), "responsive target was not synchronized");
                Check(!WaitForForegroundNotification(IntPtr.Zero, 50), "invalid HWND treated as synchronized");
            });

            Test("app icons are copies, so disposing one never harms another", delegate
            {
                // CopyIconSafe must hand back a COPY. Adopting a live HICON
                // would mean disposing this Icon destroys the target window's
                // own icon and blanks it on screen and in the taskbar - so the
                // property that matters is independence, which is observable:
                // disposing one copy must leave the others and the source
                // intact and renderable.
                //
                // It deliberately does NOT assert handle ownership: making the
                // copy owned costs a second Clone() per icon, and icon loading
                // runs on the Alt+Tab startup path where that measurably cost us
                // switch reliability (10 failures per 25 gestures versus 0).
                // See the note on CopyIconSafe.
                Icon source = MakeTrayIcon();
                IntPtr src = source.Handle;
                try
                {
                    Icon a = CopyIconSafe(src);
                    Icon b = CopyIconSafe(src);
                    Check(a != null && b != null, "CopyIconSafe returned nothing for a valid icon");
                    Check(a.Handle != b.Handle, "two copies shared one handle");

                    a.Dispose();          // must not destroy b, nor src
                    Check(b.Handle != IntPtr.Zero, "disposing one copy destroyed the other");
                    Check(RendersAsIcon(b), "the surviving copy stopped rendering after the other was disposed");

                    Icon third = CopyIconSafe(src);
                    Check(third != null, "disposing a copy destroyed the source icon");
                    if (third != null) third.Dispose();

                    b.Dispose();
                    Check(CopyIconSafe(IntPtr.Zero) == null, "a zero handle produced an icon");
                }
                finally { NativeMethods.DestroyIcon(src); }
            });

            Test("an out-of-range commit index is ignored, not fatal", delegate
            {
                // The index arrives as a posted message parameter, so it is
                // untrusted input. Before the guard this reached _apps[_index]
                // with no try/catch anywhere on the path WndProc -> Commit.
                bool session = _session;
                int savedIndex = _index;
                try
                {
                    _session = true;
                    _apps.Clear();
                    _apps.Add(new AppEntry { ReprHwnd = new IntPtr(1), Exe = "a.exe", Key = "a.exe" });
                    foreach (int bad in new int[] { -1, 1, 999999, int.MaxValue })
                    {
                        string outp = CaptureLog(delegate { DispatchAppMsg(NativeMethods.WM_APP_COMMITAT, new IntPtr(bad)); });
                        Check(outp.Contains("out of range"), "index " + bad + " was not rejected");
                        Check(_index == 0 || _index == savedIndex, "index " + bad + " corrupted the selection");
                    }
                }
                finally { _apps.Clear(); _index = savedIndex; _session = session; }
            });

            Test("a failing app message never escapes into the message pump", delegate
            {
                // HandleAppMsg must contain whatever the dispatch throws: the
                // whole chain runs inside WndProc, so an escaping exception
                // unwinds out of the message loop and kills the process.
                // WM_APP_NEXT against an empty list makes MoveIndex divide by
                // _apps.Count - genuinely fatal, and unlike a bad commit index
                // it is not intercepted by the range guard, so this exercises
                // the wrapper itself.
                bool session = _session;
                try
                {
                    _session = true;
                    _apps.Clear();
                    string outp = CaptureLog(delegate
                    {
                        HandleAppMsg(NativeMethods.WM_APP_NEXT, IntPtr.Zero);
                    });
                    Check(outp.Contains("app message failed"), "the failure was not caught and logged: " + outp);
                    Check(!_session, "the session was left up after a failed message");
                }
                catch (Exception e) { throw new Exception("exception escaped HandleAppMsg: " + e.Message); }
                finally { _apps.Clear(); _session = session; }
            });

            Test("an untitled window with real size stays switchable", delegate
            {
                // A missing SetWindowText must not remove an app from the
                // switcher: Foxmail's main frame (TFoxMainFrm.UnicodeClass)
                // never sets a title, so the old "title.Length == 0" rule made
                // the whole application invisible in the cycle.
                //
                // What is checked here is the rule, not one machine's windows:
                // the predicate must judge on real size, and must not require
                // a title. A hairline helper must still be rejected - that is
                // what the size check is for, since tooltips and tray icons
                // are all a few pixels.
                IntPtr w = NativeMethods.GetDesktopWindow();
                string desktopVerdict = AltTabIneligibilityReason(w);
                Check(desktopVerdict != null, "the desktop window was accepted into the cycle");
                Check(desktopVerdict != "no-title", "an untitled window is still rejected for having no title");
            });

            Test("overlay display and cancellation preserve foreground", delegate
            {
                IntPtr before = NativeMethods.GetForegroundWindow();
                using (var panel = new PanelForm())
                using (var chrome = new ChromeForm())
                {
                    chrome.Owner = panel;
                    foreach (Form window in new Form[] { panel, chrome })
                    {
                        window.SetBounds(40, 40, 200, 100);
                        window.Show();
                        Application.DoEvents();
                        Check(NativeMethods.IsWindowVisible(window.Handle), "overlay did not show");
                        Check(NativeMethods.GetForegroundWindow() == before, "show changed foreground");
                    }
                    panel.Hide();
                    chrome.Hide();
                    Application.DoEvents();
                    Check(!NativeMethods.IsWindowVisible(panel.Handle)
                        && !NativeMethods.IsWindowVisible(chrome.Handle), "cancel left an overlay visible");
                    Check(NativeMethods.GetForegroundWindow() == before, "cancel changed foreground");
                }
            });


            Test("activation refuses handles it cannot claim", delegate
            {
                Check(!ForceForeground(IntPtr.Zero), "a zero HWND was treated as claimable");
                Check(!ForceForeground(new IntPtr(0xFFFF0000)), "an invalid HWND was treated as claimable");
                Check(ResolveActivationTarget(IntPtr.Zero) == IntPtr.Zero,
                    "invalid activation target was unexpectedly changed");
            });

            Test("a disabled owned popup resolves to the root's modal dialog", delegate
            {
                // A disabled entry is not always the window that holds the
                // dialog: the entry can be a popup owned by the root, while the
                // dialog that needs the input belongs to that root. Starting
                // the walk at the popup makes GetLastActivePopup return the
                // popup itself, so the walk stops one hop early and activation
                // lands on a window that cannot take input.
                IntPtr restore = NativeMethods.GetForegroundWindow();
                var rootForm = new Form();
                var popupForm = new Form();
                var modalForm = new Form();
                try
                {
                    rootForm.Text = "AppHopper self-test root";
                    popupForm.Text = "AppHopper self-test popup";
                    modalForm.Text = "AppHopper self-test modal";
                    rootForm.SetBounds(40, 40, 220, 120);
                    popupForm.SetBounds(60, 60, 220, 120);
                    modalForm.SetBounds(80, 80, 220, 120);
                    popupForm.Owner = rootForm;
                    modalForm.Owner = rootForm;
                    rootForm.Show();
                    popupForm.Show();
                    modalForm.Show();
                    modalForm.Activate();
                    Application.DoEvents();
                    Check(OwnerChainRoot(popupForm.Handle) == rootForm.Handle,
                        "the popup is not owned by the root");
                    Check(OwnerChainRoot(modalForm.Handle) == rootForm.Handle,
                        "the modal is not owned by the root");
                    // A dialog disables its owner; the popup stands in for a
                    // disabled entry next to it.
                    NativeMethods.EnableWindow(rootForm.Handle, false);
                    NativeMethods.EnableWindow(popupForm.Handle, false);
                    try
                    {
                        Check(!NativeMethods.IsWindowEnabled(popupForm.Handle),
                            "the entry window did not become disabled");
                        Check(ResolveActivationTarget(popupForm.Handle) == modalForm.Handle,
                            "a disabled owned popup resolved to itself instead of the root modal");
                    }
                    finally
                    {
                        NativeMethods.EnableWindow(popupForm.Handle, true);
                        NativeMethods.EnableWindow(rootForm.Handle, true);
                    }
                }
                finally
                {
                    modalForm.Hide();
                    popupForm.Hide();
                    rootForm.Hide();
                    Application.DoEvents();
                    modalForm.Dispose();
                    popupForm.Dispose();
                    rootForm.Dispose();
                    if (restore != IntPtr.Zero && NativeMethods.IsWindow(restore))
                        NativeMethods.SetForegroundWindow(restore);
                }
            });

            Test("the enabled preference survives a restart", delegate
            {
                // The tray toggle used to live only in memory, so unticking it
                // reverted on the next launch. Round-trip it and restore
                // whatever the machine had before, so the suite never changes
                // the user's real setting.
                object previous = null;
                bool hadPrevious = false;
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (key != null)
                    {
                        previous = key.GetValue("Enabled");
                        hadPrevious = previous != null;
                    }
                }
                try
                {
                    SaveEnabled(false);
                    Check(!LoadEnabled(), "a disabled preference was not persisted");
                    SaveEnabled(true);
                    Check(LoadEnabled(), "an enabled preference was not persisted");
                }
                finally
                {
                    using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey, true))
                    {
                        if (key != null)
                        {
                            if (hadPrevious) key.SetValue("Enabled", previous, Microsoft.Win32.RegistryValueKind.DWord);
                            else key.DeleteValue("Enabled", false);
                        }
                    }
                }
            });

            Test("eligibility memoization preserves the owner-chain verdict", delegate
            {
                // Exercise the owner-chain rule itself, not just the shared
                // chain checks: the desktop window short-circuits to "desktop"
                // before the owner rule, so a visible popup under a presentable
                // root is used instead. Direct and cached must agree, and the
                // popup must collapse into its root.
                using (var root = new GroupingTestForm())
                using (var popup = new GroupingTestForm())
                {
                    root.SetBounds(40, 40, 200, 100);
                    popup.SetBounds(80, 80, 200, 100);
                    root.Show();
                    popup.Owner = root;
                    popup.Show();
                    Application.DoEvents();
                    var memo = new Dictionary<IntPtr, string>();
                    string direct = AltTabIneligibilityReason(popup.Handle);
                    string cached = EligibilityMemoized(popup.Handle, memo);
                    Check(direct == "owned-popup", "a presentable root did not collapse its owned popup");
                    Check(cached == direct, "memoized verdict \"" + cached + "\" != direct \"" + direct + "\"");
                    // Second call must come from the cache and agree.
                    Check(EligibilityMemoized(popup.Handle, memo) == cached, "cached verdict changed between calls");
                }
            });

            Test("incremental focus-ring chrome update matches full render pixel-for-pixel", delegate
            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                bool savedHasBounds = _panelHasBounds, savedHasRgn = _panelHasRgn, savedHasBg = _panelHasBg;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panelHasBounds = _panelHasRgn = _panelHasBg = false;
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        IntPtr hp = panel.Handle, hc = chrome.Handle;
                        GC.KeepAlive(hp); GC.KeepAlive(hc);
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.5;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 4, _scale, ref _layout);
                        _scale = _layout.scale;
                        _apps.Clear();
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(1), Exe = "a.exe", Key = "a|1", Title = "Window Zero", Icon = SystemIcons.Application, Thumb = new IntPtr(1) });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(2), Exe = "b.exe", Key = "b|2", Title = "Window One", Icon = SystemIcons.Information, Thumb = new IntPtr(2) });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(3), Exe = "c.exe", Key = "c|3", Title = "Cloaked Window", Icon = SystemIcons.Warning, Thumb = IntPtr.Zero });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(4), Exe = "d.exe", Key = "d|4", Title = "Window Three", Icon = SystemIcons.Error, Thumb = new IntPtr(4) });
                        _pageStart = 0;

                        _index = 0;
                        RenderChrome(true, false);
                        Check(_chromeBits != IntPtr.Zero && _chromeW == _layout.panelW && _chromeH == _layout.panelH,
                            "chrome DIB surface was not initialized");
                        int byteCount = _chromeW * _chromeH * 4;
                        byte[] fullAt0 = new byte[byteCount];
                        Marshal.Copy(_chromeBits, fullAt0, 0, byteCount);

                        // Preview hole center on card 0 (Thumb != 0) must be transparent; card 2 (Thumb == 0) must be opaque.
                        NativeMethods.RECT t0 = Logic.TileRect(ref _layout, 0);
                        NativeMethods.RECT pv0 = Logic.PreviewRect(ref _layout, t0);
                        int cx0 = (pv0.Left + pv0.Right) / 2, cy0 = (pv0.Top + pv0.Bottom) / 2;
                        Check(fullAt0[(cy0 * _chromeW + cx0) * 4 + 3] == 0, "thumbnail preview hole was not transparent");

                        NativeMethods.RECT t2 = Logic.TileRect(ref _layout, 2);
                        NativeMethods.RECT pv2 = Logic.PreviewRect(ref _layout, t2);
                        int cx2 = (pv2.Left + pv2.Right) / 2, cy2 = (pv2.Top + pv2.Bottom) / 2;
                        Check(fullAt0[(cy2 * _chromeW + cx2) * 4 + 3] == 255, "solid card preview center was not opaque");

                        NativeMethods.RECT hdr0 = Logic.HeaderRect(ref _layout, t0);
                        byte maxHdrAlpha = 0;
                        byte baseHeaderAlpha = CardColor(_sessionLight).A;
                        for (int y = t0.Top + 4; y < t0.Top + _layout.headerH - 4; y++)
                            for (int x = hdr0.Left; x < hdr0.Right; x++)
                            {
                                byte a = fullAt0[(y * _chromeW + x) * 4 + 3];
                                if (a > maxHdrAlpha) maxHdrAlpha = a;
                            }
                        Check(maxHdrAlpha > baseHeaderAlpha, "card header icon/title did not render onto header surface");

                        // Incremental 0 -> 1 must match full render at 1 byte-for-byte.
                        _index = 1;
                        RenderChrome(false, false);
                        byte[] incAt1 = new byte[byteCount];
                        Marshal.Copy(_chromeBits, incAt1, 0, byteCount);

                        _index = 1;
                        RenderChrome(true, false);
                        byte[] fullAt1 = new byte[byteCount];
                        Marshal.Copy(_chromeBits, fullAt1, 0, byteCount);

                        for (int k = 0; k < byteCount; k++)
                            if (incAt1[k] != fullAt1[k])
                                throw new Exception("incremental 0->1 differed from full render at byte " + k
                                    + " (pixel " + ((k / 4) % _chromeW) + "," + ((k / 4) / _chromeW)
                                    + " ch=" + (k % 4) + ": inc=" + incAt1[k] + " vs full=" + fullAt1[k] + ")");

                        // Incremental 1 -> 0 must match full render at 0 byte-for-byte.
                        _index = 0;
                        RenderChrome(false, false);
                        byte[] incBackTo0 = new byte[byteCount];
                        Marshal.Copy(_chromeBits, incBackTo0, 0, byteCount);

                        for (int k = 0; k < byteCount; k++)
                            if (incBackTo0[k] != fullAt0[k])
                                throw new Exception("incremental 1->0 differed from full render at byte " + k
                                    + " (pixel " + ((k / 4) % _chromeW) + "," + ((k / 4) / _chromeW)
                                    + " ch=" + (k % 4) + ": inc=" + incBackTo0[k] + " vs full=" + fullAt0[k] + ")");

                        RevealOverlay();
                        HideOverlay();
                        Check(_chromePageValid && _chromeSubmittedOnce,
                            "closing an unchanged page discarded its ready-to-show chrome");
                        _apps[0].Thumb = new IntPtr(11);
                        _apps[1].Thumb = new IntPtr(12);
                        _apps[3].Thumb = new IntPtr(14);
                        Check(ChromePageMatches(), "new thumbnail handles prevented reuse of the same chrome");
                        RenderChrome(!ChromePageMatches(), false);
                        RevealOverlay();
                        Check(NativeMethods.IsWindowVisible(hp) && NativeMethods.IsWindowVisible(hc),
                            "the cached chrome could not be shown again");

                        string originalTitle = _apps[0].Title;
                        _apps[0].Title = "Renamed window";
                        Check(!ChromePageMatches(), "renamed window reused stale chrome");
                        _apps[0].Title = originalTitle;
                        Icon originalIcon = _apps[0].Icon;
                        _apps[0].Icon = SystemIcons.Shield;
                        Check(!ChromePageMatches(), "updated icon reused stale chrome");
                        _apps[0].Icon = originalIcon;
                        IntPtr originalThumb = _apps[0].Thumb;
                        _apps[0].Thumb = IntPtr.Zero;
                        Check(!ChromePageMatches(), "missing preview reused the old preview hole");
                        _apps[0].Thumb = originalThumb;
                        var first = _apps[0];
                        _apps[0] = _apps[1];
                        _apps[1] = first;
                        Check(!ChromePageMatches(), "reordered cards reused the previous order on screen");
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                    _panelHasBounds = savedHasBounds; _panelHasRgn = savedHasRgn; _panelHasBg = savedHasBg;
                }
            });

            Test("full chrome paint sub-stages are measured", delegate
            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panelHasBounds = _panelHasRgn = _panelHasBg = false;
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        GC.KeepAlive(panel.Handle); GC.KeepAlive(chrome.Handle);
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.5;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 12, _scale, ref _layout);
                        _scale = _layout.scale;
                        _apps.Clear();
                        for (int i = 0; i < 12; i++)
                            _apps.Add(new AppEntry { ReprHwnd = new IntPtr(i + 1), Exe = "bench" + i + ".exe", Key = "bench" + i + "|" + (i + 1), Title = "Bench Window " + i, Icon = SystemIcons.Application, Thumb = i % 3 == 2 ? IntPtr.Zero : new IntPtr(i + 1) });
                        _pageStart = 0;
                        _index = 0;
                        // Warm one paint so font/template/DIB creation is excluded.
                        RenderChrome(true, false);
                        const int paints = 20;

                        // Full path: force the geometry check to fail so the
                        // whole surface is cleared and repainted.
                        _chromeResTicks = _chromeZeroTicks = _chromeCardsTicks = _chromeRingTicks = 0;
                        _chromeFullPaints = 0;
                        var fullWatch = Stopwatch.StartNew();
                        for (int i = 0; i < paints; i++)
                        {
                            _index = i % _apps.Count;
                            _chromePageValid = false;
                            RenderChrome(true, false);
                        }
                        fullWatch.Stop();
                        double ms = 1000.0 / Stopwatch.Frequency;
                        Console.WriteLine("chrome full paint x" + paints + " avg=" + (fullWatch.Elapsed.TotalMilliseconds / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + "ms res=" + (_chromeResTicks * ms / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " zero=" + (_chromeZeroTicks * ms / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " cards=" + (_chromeCardsTicks * ms / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " ringSubmit=" + (_chromeRingTicks * ms / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + " size=" + _chromeW + "x" + _chromeH);
                        Check(_chromeFullPaints == paints, "full paint sub-stages were not recorded");

                        // Differential path: same geometry, one card's content
                        // changes per iteration.
                        _chromeResTicks = _chromeZeroTicks = _chromeCardsTicks = _chromeRingTicks = 0;
                        _chromeFullPaints = 0;
                        var diffWatch = Stopwatch.StartNew();
                        for (int i = 0; i < paints; i++)
                        {
                            _index = i % _apps.Count;
                            _apps[i % _apps.Count].Title = "Bench Window " + i + " changed";
                            RenderChrome(true, false);
                        }
                        diffWatch.Stop();
                        Console.WriteLine("chrome differential x" + paints + " avg=" + (diffWatch.Elapsed.TotalMilliseconds / paints).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                            + "ms size=" + _chromeW + "x" + _chromeH);
                        Check(_chromeFullPaints == 0, "differential path fell back to a full paint");
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _chromeResTicks = _chromeZeroTicks = _chromeCardsTicks = _chromeRingTicks = 0;
                    _chromeFullPaints = 0;
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                }
            });

            Test("differential chrome repaint matches a full repaint byte for byte", delegate
            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panelHasBounds = _panelHasRgn = _panelHasBg = false;
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        GC.KeepAlive(panel.Handle); GC.KeepAlive(chrome.Handle);
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.5;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 9, _scale, ref _layout);
                        _scale = _layout.scale;
                        _apps.Clear();
                        for (int i = 0; i < 9; i++)
                            _apps.Add(new AppEntry { ReprHwnd = new IntPtr(i + 1), Exe = "diff" + i + ".exe", Key = "diff" + i + "|" + (i + 1), Title = "Diff Window " + i, Icon = SystemIcons.Application, Thumb = new IntPtr(i + 1) });
                        _pageStart = 0;
                        _index = 0;
                        RenderChrome(true, false);
                        int byteCount = _chromeW * _chromeH * 4;

                        // Each mutation exercises one difference the differential
                        // path has to repaint: title, icon, thumbnail state, and
                        // the focus ring moving to another card.
                        for (int round = 0; round < 6; round++)
                        {
                            int slot = round % _apps.Count;
                            switch (round % 3)
                            {
                                case 0: _apps[slot].Title = "Renamed " + round; break;
                                case 1: _apps[slot].Icon = SystemIcons.Information; break;
                                default: _apps[slot].Thumb = IntPtr.Zero; break;
                            }
                            _index = (slot + 3) % _apps.Count;

                            bool reuse = ChromeGeometryMatches(_layout.panelW, _layout.panelH)
                                && ChromeCardsStampable(_layout.panelW, _layout.panelH);
                            Check(reuse, "round " + round + " did not take the differential path");
                            RenderChrome(true, false);
                            byte[] differential = new byte[byteCount];
                            Marshal.Copy(_chromeBits, differential, 0, byteCount);

                            _chromePageValid = false;
                            RenderChrome(true, false);
                            byte[] full = new byte[byteCount];
                            Marshal.Copy(_chromeBits, full, 0, byteCount);
                            for (int k = 0; k < byteCount; k++)
                                if (differential[k] != full[k])
                                    throw new Exception("differential paint differed from full paint at round " + round
                                        + " byte " + k + " (pixel " + ((k / 4) % _chromeW) + "," + ((k / 4) / _chromeW)
                                        + " ch=" + (k % 4) + ": diff=" + differential[k] + " vs full=" + full[k] + ")");
                        }
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                }
            });

            Test("atomic overlay reveal keeps chrome above panel without stealing foreground", delegate
            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                bool savedHasBounds = _panelHasBounds, savedHasRgn = _panelHasRgn, savedHasBg = _panelHasBg;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panelHasBounds = _panelHasRgn = _panelHasBg = false;
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        IntPtr hp = panel.Handle, hc = chrome.Handle;
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.0;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 2, _scale, ref _layout);
                        _scale = _layout.scale;
                        _apps.Clear();
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(1), Exe = "a.exe", Key = "a|1", Title = "First", Icon = SystemIcons.Application });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(2), Exe = "b.exe", Key = "b|2", Title = "Second", Icon = SystemIcons.Application });
                        _index = 1;
                        _pageStart = 0;

                        IntPtr fgBefore = NativeMethods.GetForegroundWindow();
                        PreparePanel();
                        RenderChrome(true, false);
                        Check(!NativeMethods.IsWindowVisible(hp) && !NativeMethods.IsWindowVisible(hc),
                            "overlay windows became visible before atomic reveal");

                        RevealOverlay();
                        Application.DoEvents();
                        Check(NativeMethods.IsWindowVisible(hp) && NativeMethods.IsWindowVisible(hc),
                            "atomic reveal did not show both windows");
                        Check(NativeMethods.GetForegroundWindow() == fgBefore, "atomic reveal changed foreground");

                        bool chromeAbovePanel = false;
                        for (IntPtr cur = NativeMethods.GetWindow(hc, 2 /*GW_HWNDNEXT*/); cur != IntPtr.Zero; cur = NativeMethods.GetWindow(cur, 2))
                        {
                            if (cur == hp) { chromeAbovePanel = true; break; }
                        }
                        Check(chromeAbovePanel, "chrome was not above panel in Z-order after reveal");

                        _index = 0;
                        RenderChrome(false, true);
                        Application.DoEvents();
                        Check(NativeMethods.IsWindowVisible(hp) && NativeMethods.IsWindowVisible(hc),
                            "incremental update hid overlay windows");
                        Check(NativeMethods.GetForegroundWindow() == fgBefore, "incremental update changed foreground");

                        HideOverlay();
                        Application.DoEvents();
                        Check(!NativeMethods.IsWindowVisible(hp) && !NativeMethods.IsWindowVisible(hc),
                            "hide left overlay visible");
                        Check(NativeMethods.GetForegroundWindow() == fgBefore, "hide changed foreground");
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                    _panelHasBounds = savedHasBounds; _panelHasRgn = savedHasRgn; _panelHasBg = savedHasBg;
                }
            });

            Test("overlay cache invalidation resets panel and chrome cache flags", delegate
            {
                bool savedHasBounds = _panelHasBounds, savedHasRgn = _panelHasRgn;
                bool savedSubmitted = _chromeSubmittedOnce, savedPageValid = _chromePageValid;
                try
                {
                    _panelHasBounds = true;
                    _panelHasRgn = true;
                    _chromeSubmittedOnce = true;
                    _chromePageValid = true;
                    InvalidateOverlayCache();
                    Check(!_panelHasBounds && !_panelHasRgn && !_chromeSubmittedOnce && !_chromePageValid,
                        "overlay cache invalidation left stale cache flags set");
                }
                finally
                {
                    _panelHasBounds = savedHasBounds; _panelHasRgn = savedHasRgn;
                    _chromeSubmittedOnce = savedSubmitted; _chromePageValid = savedPageValid;
                }
            });

            Test("icon bitmap cache preserves hits at capacity before evicting on miss", delegate
            {
                var savedCache = new Dictionary<Icon, Bitmap>(_iconBitmapCache);
                int savedSize = _iconBitmapSize;
                var clones = new List<Icon>(256);
                Icon extra = null;
                try
                {
                    _iconBitmapCache.Clear();
                    _iconBitmapSize = 0;
                    for (int i = 0; i < 256; i++)
                    {
                        var cloned = (Icon)SystemIcons.Application.Clone();
                        clones.Add(cloned);
                        Check(GetIconBitmap(cloned, 16) != null, "failed to rasterize test icon " + i);
                    }
                    Check(_iconBitmapCache.Count == 256, "cache did not reach 256 capacity: " + _iconBitmapCache.Count);
                    Bitmap first = GetIconBitmap(clones[0], 16);
                    Bitmap hit = GetIconBitmap(clones[0], 16);
                    Check(ReferenceEquals(first, hit) && _iconBitmapCache.Count == 256,
                        "cache hit at capacity evicted existing entries");

                    extra = (Icon)SystemIcons.Information.Clone();
                    Bitmap inserted = GetIconBitmap(extra, 16);
                    Check(inserted != null && _iconBitmapCache.Count == 1 && _iconBitmapCache.ContainsKey(extra),
                        "cache miss at capacity did not evict and insert new icon");
                }
                finally
                {
                    ClearIconBitmapCache();
                    foreach (var kv in savedCache) _iconBitmapCache[kv.Key] = kv.Value;
                    _iconBitmapSize = savedSize;
                    foreach (var iconItem in clones) iconItem.Dispose();
                    if (extra != null) extra.Dispose();
                }
            });

            Test("popup delay clamps bounds and deferred reveal skips overlay on quick tap", delegate
            {
                Check(ClampPopupDelayMs(-5) == 0 && ClampPopupDelayMs(80) == 80 && ClampPopupDelayMs(5000) == MaxPopupDelayMs,
                    "popup delay clamp failed");
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedSession = _session, savedRevealed = _overlayRevealed;
                int savedDelay = _popupDelayMs;
                try
                {
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        IntPtr hp = panel.Handle, hc = chrome.Handle;
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.0;
                        _popupDelayMs = 80;
                        Logic.ComputeLayout(new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, 2, _scale, ref _layout);
                        _scale = _layout.scale;
                        _apps.Clear();
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(1), Exe = "a.exe", Key = "a|1", Title = "First", Icon = SystemIcons.Application });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(2), Exe = "b.exe", Key = "b|2", Title = "Second", Icon = SystemIcons.Application });
                        _index = 1;
                        _pageStart = 0;
                        _session = true;
                        _overlayRevealed = false;

                        EndSession();
                        Check(!NativeMethods.IsWindowVisible(hp) && !NativeMethods.IsWindowVisible(hc),
                            "quick-tap EndSession left overlay visible");

                        _apps.Clear();
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(1), Exe = "a.exe", Key = "a|1", Title = "First", Icon = SystemIcons.Application });
                        _apps.Add(new AppEntry { ReprHwnd = new IntPtr(2), Exe = "b.exe", Key = "b|2", Title = "Second", Icon = SystemIcons.Application });
                        _index = 1;
                        _pageStart = 0;
                        _session = true;
                        _overlayRevealed = false;
                        MoveIndex(1);
                        Check(_overlayRevealed && NativeMethods.IsWindowVisible(hp) && NativeMethods.IsWindowVisible(hc),
                            "MoveIndex before reveal did not show overlay immediately");
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _session = savedSession; _overlayRevealed = savedRevealed;
                    _popupDelayMs = savedDelay;
                }
            });

            Test("pid exe cache hits and invalidates when process creation time changes", delegate
            {
                uint pid = (uint)ProcessId;
                PidExeCacheEntry saved;
                bool hadSaved = _pidExeCache.TryGetValue(pid, out saved);
                try
                {
                    _pidExeCache.Remove(pid);
                    string realExe = ExePathOfPidCached(pid, false);
                    Check(!string.IsNullOrEmpty(realExe) && _pidExeCache.ContainsKey(pid),
                        "pid exe cache did not populate for current process");

                    _pidExeCache[pid] = new PidExeCacheEntry { CreationTime = 1, Exe = @"C:\stale\fake.exe", LastVerifiedMs = 0 };
                    string refreshed = ExePathOfPidCached(pid, false);
                    Check(string.Equals(refreshed, realExe, StringComparison.OrdinalIgnoreCase),
                        "pid exe cache did not invalidate on creation time mismatch");
                }
                finally
                {
                    if (hadSaved) _pidExeCache[pid] = saved;
                    else _pidExeCache.Remove(pid);
                }
            });

            Test("two-slot chrome surface LRU avoids full repaints on alternating 10 and 11 cards", delegate
            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        IntPtr hp = panel.Handle, hc = chrome.Handle;
                        GC.KeepAlive(hp); GC.KeepAlive(hc);
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.0;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        var work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
                        var list10 = new List<AppEntry>();
                        var list11 = new List<AppEntry>();
                        for (int i = 0; i < 11; i++)
                        {
                            var e = new AppEntry
                            {
                                ReprHwnd = new IntPtr(i + 1),
                                Exe = "app" + i + ".exe",
                                Key = "app" + i + "|" + (i + 1),
                                Title = "App " + i,
                                Icon = SystemIcons.Application
                            };
                            if (i < 10) list10.Add(e);
                            list11.Add(e);
                        }

                        _scale = 1.0;
                        _apps.Clear(); _apps.AddRange(list10);
                        Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                        _scale = _layout.scale;
                        _index = 1; _pageStart = 0;
                        RenderChrome(true, false);

                        _scale = 1.0;
                        _apps.Clear(); _apps.AddRange(list11);
                        Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                        _scale = _layout.scale;
                        _index = 1; _pageStart = 0;
                        RenderChrome(true, false);

                        _chromeResTicks = _chromeZeroTicks = _chromeCardsTicks = _chromeRingTicks = 0;
                        _chromeFullPaints = 0;
                        for (int round = 0; round < 4; round++)
                        {
                            _scale = 1.0;
                            _apps.Clear(); _apps.AddRange((round % 2 == 0) ? list10 : list11);
                            Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                            _scale = _layout.scale;
                            _index = 1; _pageStart = 0;
                            bool reuse = ChromePageMatches();
                            RenderChrome(!reuse, false);
                        }
                        Check(_chromeFullPaints == 0, "alternating 10/11 card layouts triggered full repaint: " + _chromeFullPaints);

                        int byteCount = _chromeW * _chromeH * 4;
                        byte[] cachedBytes = new byte[byteCount];
                        Marshal.Copy(_chromeBits, cachedBytes, 0, byteCount);
                        _chromePageValid = false;
                        RenderChrome(true, false);
                        byte[] fullBytes = new byte[byteCount];
                        Marshal.Copy(_chromeBits, fullBytes, 0, byteCount);
                        for (int k = 0; k < byteCount; k++)
                            if (cachedBytes[k] != fullBytes[k])
                                throw new Exception("2-slot LRU chrome differed from full paint at byte " + k);
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                }
            });

            Test("async thumbnail unregister queue drains cleanly", delegate
            {
                _pendingUnregisterThumbs.Enqueue(IntPtr.Zero);
                _pendingUnregisterThumbs.Enqueue(new IntPtr(0x1234));
                DrainPendingUnregisterThumbs();
                Check(_pendingUnregisterThumbs.Count == 0, "pending thumbnail queue did not drain");
            });

            Test("hook health timer interval backs off when idle and resets on pending work", delegate
            {
                Check(DesiredHookHealthIntervalMs(true, 60000) == 250, "pending work did not select 250ms");
                Check(DesiredHookHealthIntervalMs(false, 500) == 2000, "active window did not select 2000ms");
                Check(DesiredHookHealthIntervalMs(false, 15000) == 15000, "medium idle did not select 15000ms");
                Check(DesiredHookHealthIntervalMs(false, 45000) == 30000, "deep idle did not select 30000ms");
            });

            Action<string, long[], string> reportBench = delegate(string name, long[] samples, string extra)
            {
                Array.Sort(samples);
                double usPerTick = 1000000.0 / Stopwatch.Frequency;
                int n = samples.Length;
                long p50 = (long)(samples[n / 2] * usPerTick);
                long p95 = (long)(samples[Math.Min(n - 1, (int)(n * 0.95))] * usPerTick);
                long p99 = (long)(samples[Math.Min(n - 1, (int)(n * 0.99))] * usPerTick);
                Console.WriteLine(name + " x" + n + " p50=" + p50 + "us p95=" + p95 + "us p99=" + p99 + "us"
                    + (string.IsNullOrEmpty(extra) ? "" : " " + extra));
            };

            try
            {
                InstallWindowEventHooks();
                for (int w = 0; w < 5; w++) EnumerateEntries(IntPtr.Zero, null);
                var enumSamples = new long[50];
                for (int i = 0; i < enumSamples.Length; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    EnumerateEntries(IntPtr.Zero, null);
                    enumSamples[i] = Stopwatch.GetTimestamp() - t0;
                }
                reportBench("bench_enum", enumSamples, "table=" + _windowTable.Count + " pidCache=" + _pidExeCache.Count);
            }
            finally { UninstallWindowEventHooks(); }

            {
                PanelForm savedPanel = _panel;
                ChromeForm savedChrome = _chrome;
                var savedApps = new List<AppEntry>(_apps);
                var savedLayout = _layout;
                double savedScale = _scale;
                int savedIndex = _index, savedPageStart = _pageStart;
                bool savedLight = _sessionLight;
                Color savedAccent = _sessionAccent;
                try
                {
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    using (var panel = new PanelForm())
                    using (var chrome = new ChromeForm())
                    {
                        chrome.Owner = panel;
                        IntPtr hp = panel.Handle, hc = chrome.Handle;
                        GC.KeepAlive(hp); GC.KeepAlive(hc);
                        _panel = panel;
                        _chrome = chrome;
                        _scale = 1.0;
                        _sessionLight = false;
                        _sessionAccent = Color.FromArgb(255, 0, 120, 215);
                        var work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
                        var list10 = new List<AppEntry>();
                        var list11 = new List<AppEntry>();
                        for (int i = 0; i < 11; i++)
                        {
                            var e = new AppEntry
                            {
                                ReprHwnd = new IntPtr(i + 1),
                                Exe = "bench" + i + ".exe",
                                Key = "bench" + i + "|" + (i + 1),
                                Title = "Bench Window " + i,
                                Icon = SystemIcons.Application
                            };
                            if (i < 10) list10.Add(e);
                            list11.Add(e);
                        }
                        _scale = 1.0;
                        _apps.Clear(); _apps.AddRange(list10);
                        Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                        _scale = _layout.scale;
                        _index = 1; _pageStart = 0;
                        RenderChrome(true, false);
                        _scale = 1.0;
                        _apps.Clear(); _apps.AddRange(list11);
                        Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                        _scale = _layout.scale;
                        _index = 1; _pageStart = 0;
                        RenderChrome(true, false);

                        _chromeFullPaints = 0;
                        var altSamples = new long[40];
                        for (int i = 0; i < altSamples.Length; i++)
                        {
                            _scale = 1.0;
                            _apps.Clear(); _apps.AddRange((i % 2 == 0) ? list10 : list11);
                            Logic.ComputeLayout(work, _apps.Count, _scale, ref _layout);
                            _scale = _layout.scale;
                            _index = 1; _pageStart = 0;
                            long t0 = Stopwatch.GetTimestamp();
                            bool reuse = ChromePageMatches();
                            RenderChrome(!reuse, false);
                            altSamples[i] = Stopwatch.GetTimestamp() - t0;
                        }
                        reportBench("bench_chrome_alternating", altSamples, "fullPaints=" + _chromeFullPaints);

                        var moveSamples = new long[60];
                        for (int i = 0; i < moveSamples.Length; i++)
                        {
                            _index = i % _apps.Count;
                            long t0 = Stopwatch.GetTimestamp();
                            RenderChrome(false, true);
                            moveSamples[i] = Stopwatch.GetTimestamp() - t0;
                        }
                        reportBench("bench_move_index", moveSamples, "");
                    }
                }
                finally
                {
                    HideOverlay();
                    DisposeChromeSurface();
                    DisposeRenderCache();
                    _panel = savedPanel; _chrome = savedChrome;
                    _apps.Clear(); _apps.AddRange(savedApps);
                    _layout = savedLayout; _scale = savedScale;
                    _index = savedIndex; _pageStart = savedPageStart;
                    _sessionLight = savedLight; _sessionAccent = savedAccent;
                }
            }

            {
                IntPtr fgOrig = NativeMethods.GetForegroundWindow();
                try
                {
                    using (var f1 = new GroupingTestForm())
                    using (var f2 = new GroupingTestForm())
                    {
                        f1.SetBounds(40, 40, 200, 100);
                        f2.SetBounds(80, 80, 200, 100);
                        f1.Show();
                        f2.Show();
                        Application.DoEvents();
                        var handoffSamples = new long[20];
                        int okCount = 0;
                        for (int i = 0; i < handoffSamples.Length; i++)
                        {
                            IntPtr target = (i % 2 == 0) ? f1.Handle : f2.Handle;
                            long t0 = Stopwatch.GetTimestamp();
                            bool ok = ForceForeground(target);
                            handoffSamples[i] = Stopwatch.GetTimestamp() - t0;
                            if (ok) okCount++;
                        }
                        reportBench("bench_commit_handoff", handoffSamples, "ok=" + okCount + "/" + handoffSamples.Length);
                    }
                }
                finally
                {
                    if (fgOrig != IntPtr.Zero && NativeMethods.IsWindow(fgOrig))
                        NativeMethods.SetForegroundWindow(fgOrig);
                }
            }


            Console.WriteLine("failures=" + _testFailures);
            return _testFailures == 0;
        }

        [STAThread]
        static void Main(string[] args)
        {
            // Cold-start milestones: every stage below is logged relative to
            // process entry, so a slow start can be attributed to argument
            // parsing, window creation, hook installation, the autostart
            // query, the first pump or warmup instead of guessed at.
            var startupWatch = Stopwatch.StartNew();
            bool selfTest = false, hookHealthTest = false, iconLatencyTest = false, logRequested = false;
            if (args.Length > 0 && args[0] == "--apply-update")
            {
                Updates.Apply(args);
                return;
            }
            string updateSignal = null;
            bool disabledFlag = false;
            int? popupDelayFlag = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--self-test") selfTest = true;
                if (a == "--hook-health-test") hookHealthTest = true;
                if (a == "--icon-latency-test") iconLatencyTest = true;
                if (a == "--log" || a == "--log-verbose") logRequested = true;
                if (a == "--log-verbose") _logVerbose = true;
                // The persisted preference is the default; the flag only
                // overrides it for this launch (the update helper uses it to
                // carry the state across the restart).
                if (a == "--disabled") disabledFlag = true;
                if (a == "--update-started" && i + 1 < args.Length) updateSignal = args[++i];
                int parsedDelay;
                if (a == "--popup-delay-ms" && i + 1 < args.Length && int.TryParse(args[++i], out parsedDelay))
                    popupDelayFlag = ClampPopupDelayMs(parsedDelay);
            }
            _enabled = disabledFlag ? false : LoadEnabled();
            _popupDelayMs = popupDelayFlag.HasValue ? popupDelayFlag.Value : LoadPopupDelayMs();

            NativeMethods.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Tests run before the singleton mutex, with no tray. The normal
            // suite routes callbacks directly; --hook-health-test additionally
            // installs/removes real hooks and verifies Windows input delivery.
            if (selfTest || hookHealthTest || iconLatencyTest)
            {
                _msg = new MsgForm();
                IntPtr probe = _msg.Handle;   // force handle creation before the suite runs
                try { Environment.ExitCode = (iconLatencyTest ? RunIconLatencyTest() : hookHealthTest ? RunHookRecoveryTests() : RunSelfTests()) ? 0 : 1; }
                finally { _msg.Dispose(); GC.KeepAlive(probe); }
                return;
            }

            bool created;
            _mutex = new Mutex(true, "Local\\AppHopper", out created);
            if (!created)
            {
                // The manifest forces an elevation prompt, so launching a
                // second copy costs the user a UAC click. Exiting silently
                // after it is indistinguishable from a failed start.
                MessageBox.Show("AppHopper is already running.\n\nUse its tray icon to change settings or exit.",
                    "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // A switcher sits idle ~99.9% of the time but must preempt
            // background load the instant the user presses Alt+Tab. Under
            // heavy system load (2026-11-21: 55% CPU, 1.5 GB free) every stage
            // of the first paint inflated 10-100x and one invocation took
            // 27 s; the stages grew proportionally, i.e. the process was
            // starved and paged, not slow. High keeps the whole chain - hook
            // callback, enumeration, render - schedulable during that burst
            // and costs nothing while idle (event-driven, near-zero CPU).
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; }
            catch { }   // A denied raise degrades to Normal; read back at startup logging.

            _healthLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppHopper", "apphopper-health.log");
            HealthLog("AppHopper v" + AppVersion + " starting enabled=" + _enabled + " hook-recovery=1"
                + " priority=" + Process.GetCurrentProcess().PriorityClass
                + " startupInitMs=" + startupWatch.ElapsedMilliseconds);
            if (logRequested)
            {
                try
                {
                    string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "apphopper.log");
                    if (!UnsafeLogFile(logPath))
                        _log = new StreamWriter(logPath, false, new UTF8Encoding(false));
                    _logBytes = 0;
                    Log("AppHopper v" + AppVersion + " starting, pid " + Process.GetCurrentProcess().Id);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            _msg = new MsgForm();
            IntPtr hMsg = _msg.Handle;
            bool sessionNotifications = NativeMethods.WTSRegisterSessionNotification(hMsg, 0 /*this session*/);
            HealthLog("session notifications=" + sessionNotifications);
            if (_log != null)
            {
                uint shellMessage = NativeMethods.RegisterWindowMessage("SHELLHOOK");
                bool watching = shellMessage != 0 && NativeMethods.RegisterShellHookWindow(hMsg);
                if (watching) _shellHookMessage = (int)shellMessage;
                Log("shell flash observer=" + watching + "; activation=foreground-handoff");
            }
            _panel = new PanelForm();
            _chrome = new ChromeForm();
            _chrome.Owner = _panel; // Keep chrome above the non-activating host.
            // Record our own handles so a stray foreground window in the commit
            // log can be told apart from one of ours.
            Log("our windows: msg=0x" + hMsg.ToInt64().ToString("X")
                + " panel=0x" + _panel.Handle.ToInt64().ToString("X")
                + " chrome=0x" + _chrome.Handle.ToInt64().ToString("X"));

            try { _vdm = (NativeMethods.IVirtualDesktopManager)new NativeMethods.VirtualDesktopManagerClass(); }
            catch { _vdm = null; }

            _hookProc = KbHookProc;
            _mouseHookProc = MouseHookProc;
            InstallKeyboardHook("startup");
            InstallForegroundHook();
            InstallWindowEventHooks();
            HealthLog("startup hooks installed at " + startupWatch.ElapsedMilliseconds + "ms");
            // A silently missing hook leaves the app looking alive but doing
            // nothing, and the failure is invisible from the outside - the
            // user just sees the OS switcher instead. Record it either way.
            Log("keyboard hook installed=" + (_hook != IntPtr.Zero)
                + " error=" + (_hook != IntPtr.Zero ? 0 : Marshal.GetLastWin32Error()));

            var menu = new ContextMenu();
            var miToggle = new MenuItem("Enabled");
            miToggle.Checked = _enabled;
            miToggle.Click += delegate
            {
                _enabled = !_enabled;
                miToggle.Checked = _enabled;
                SaveEnabled(_enabled);
                HealthLog("enabled=" + _enabled);
                if (_enabled) RequestHookRecovery("enabled by user");
            };
            try { MigrateStartup(); }
            catch (Exception ex)
            {
                MessageBox.Show("Unable to migrate the previous autostart setting.\n\n" + ex.Message,
                    "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            var miStartup = new MenuItem("Start with Windows");
            miStartup.Checked = StartupEnabled();
            miStartup.Click += delegate
            {
                // Act on what the menu SHOWS, then re-read the truth. Querying
                // the task again here made the click a no-op whenever the task
                // had been changed externally and the check mark was stale.
                bool install = !miStartup.Checked;
                try { SetStartup(install); }
                catch (Exception ex)
                {
                    MessageBox.Show("Unable to change the logon task. AppHopper must be running as administrator"
                        + " and the Task Scheduler service must be available.\n\n" + ex.Message,
                        "AppHopper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                miStartup.Checked = StartupEnabled();
            };
            // No Popup handler: reading the scheduled task is a cross-process
            // COM call, and running it there stalled the menu from opening
            // whenever the Task Scheduler service was slow. The click re-reads
            // the state after every change, which is the only place it moves.
            var miExit = new MenuItem("Exit");
            miExit.Click += delegate { RequestExit(); };
            var miUpdate = new MenuItem("Get updates...");
            miUpdate.Click += delegate { Updates.Click(miUpdate, miExit); };
            menu.MenuItems.Add(miToggle);
            menu.MenuItems.Add(miStartup);
            menu.MenuItems.Add(new MenuItem("-"));
            menu.MenuItems.Add(miUpdate);
            menu.MenuItems.Add(new MenuItem("-"));
            menu.MenuItems.Add(miExit);

            var icon = new NotifyIcon();
            _notifyIcon = icon;
            _trayIcon = MakeTrayIcon();
            icon.Icon = _trayIcon;
            icon.Text = "AppHopper " + AppVersion + " - Alt+Tab across windows";
            icon.ContextMenu = menu;
            icon.Visible = true;
            HealthLog("startup tray ready at " + startupWatch.ElapsedMilliseconds + "ms");

            // The tray icon uses a fixed brand palette (see MakeTrayIcon), so
            // there is nothing to recolor on accent/theme changes - unlike the
            // panel's focus ring, the tray deliberately has no
            // UserPreferenceChanged hook.

            // Watchdog: if the Alt release never arrives through the hook
            // (timeout, injection hiccup, focus race), commit anyway instead of
            // leaving the overlay up and swallowing clicks forever. The
            // session owns this timer so it never polls while idle.
            _sessionWatchdog = CreateSessionWatchdog();

            // A nonzero handle does not prove Windows still calls the hook.
            // Parsec need not generate a WTS session notification: probe the
            // input chain and recover at an idle boundary independently.
            _hookHealthTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _hookHealthTimer.Tick += delegate { ReconcileForeground(); HookHealthTick(HookClock.ElapsedMilliseconds); UpdateHookHealthTimerInterval(); };
            _hookHealthTimer.Start();

            // Live refresh: catches windows closed while the overlay is up.
            _refreshTimer = new System.Windows.Forms.Timer { Interval = 120 };
            _refreshTimer.Tick += delegate { RefreshTick(); };

            _revealDelayTimer = new System.Windows.Forms.Timer { Interval = Math.Max(1, _popupDelayMs) };
            _revealDelayTimer.Tick += delegate
            {
                _revealDelayTimer.Stop();
                if (_session && !_overlayRevealed && !_committing) ShowSessionOverlay();
            };
            if (updateSignal != null)
            {
                // Signal only after the message pump is running: a timer
                // tick proves Application.Run has started processing, unlike
                // the pre-Run point used before, where a crash before the
                // first pump still counted as a successful update and the
                // helper deleted the rollback backup. The event is created
                // by the update helper, not here; a stale or malformed
                // --update-started must not brick startup.
                var signalTimer = new System.Windows.Forms.Timer { Interval = 500 };
                signalTimer.Tick += delegate
                {
                    signalTimer.Stop();
                    signalTimer.Dispose();
                    try { Updates.SignalStarted(updateSignal); }
                    catch (Exception ex) { HealthLog("update-started signal failed: " + ex.Message); }
                };
                signalTimer.Start();
            }

            var warmupTimer = new System.Windows.Forms.Timer { Interval = 150 };
            warmupTimer.Tick += delegate
            {
                if (warmupTimer != null)
                {
                    warmupTimer.Stop();
                    warmupTimer.Dispose();
                    warmupTimer = null;
                }
                HealthLog("startup warmup begins at " + startupWatch.ElapsedMilliseconds + "ms");
                WarmupOverlay();
                HealthLog("startup warmup finished at " + startupWatch.ElapsedMilliseconds + "ms");
            };
            warmupTimer.Start();

            // A 0-interval timer's first tick only fires once the message pump
            // is running, which makes it the first-pump milestone.
            var firstPumpTimer = new System.Windows.Forms.Timer { Interval = 1 };
            firstPumpTimer.Tick += delegate
            {
                firstPumpTimer.Stop();
                firstPumpTimer.Dispose();
                HealthLog("startup message pump running at " + startupWatch.ElapsedMilliseconds + "ms");
            };
            firstPumpTimer.Start();

            Application.Run();

            if (warmupTimer != null)
            {
                warmupTimer.Dispose();
                warmupTimer = null;
            }
            if (_foregroundHook != IntPtr.Zero)
            {
                try { NativeMethods.UnhookWinEvent(_foregroundHook); } catch { }
                _foregroundHook = IntPtr.Zero;
                _foregroundCallback = null;
            }
            UninstallWindowEventHooks();
            _hookHealthTimer.Dispose();
            if (_revealDelayTimer != null) _revealDelayTimer.Dispose();
            if (_iconRefreshTimer != null) _iconRefreshTimer.Dispose();
            if (sessionNotifications) NativeMethods.WTSUnRegisterSessionNotification(hMsg);
            HealthLog("stopped");
            EndSession();
            DrainPendingUnregisterThumbs();
            _sessionWatchdog.Dispose();
            DisposeChromeSurface();
            DisposeRenderCache();
            if (_shellHookMessage != 0)
            {
                NativeMethods.DeregisterShellHookWindow(hMsg);
                _shellHookMessage = 0;
            }
            icon.Visible = false;
            _notifyIcon = null;
            if (_log != null) _log.Dispose();
            FlushHealthLog(500);
        }
    }
}
