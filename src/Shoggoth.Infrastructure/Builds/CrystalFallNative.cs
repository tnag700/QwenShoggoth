using System;
using System.Runtime.InteropServices;

namespace Shoggoth.Infrastructure.Builds
{
    internal static class CrystalFallNative
    {
        private const string User = "user32.dll", Gdi = "gdi32.dll", Kernel = "kernel32.dll";

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct Startup
        {
            public int Size;
            public IntPtr Reserved;
            public string Desktop;
            public IntPtr Title;
            public int X, Y, Width, Height, Cols, Rows, Fill, Flags;
            public short Show, ReservedSize;
            public IntPtr Extra, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Child
        {
            public IntPtr Process, Thread;
            public uint ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfo
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, ImageSize, XPels, YPels, Colors, Important, FirstColor;
        }

        internal delegate bool Visit(IntPtr hwnd, IntPtr param);

        [DllImport(User, CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, int access, IntPtr attrs);
        [DllImport(User)] internal static extern bool CloseDesktop(IntPtr desktop);
        [DllImport(User)] internal static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport(User, SetLastError = true)] internal static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport(User)] internal static extern bool EnumDesktopWindows(IntPtr desktop, Visit visit, IntPtr param);
        [DllImport(User)] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport(User)] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport(User)] internal static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
        [DllImport(User, CharSet = CharSet.Unicode)]
        internal static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder text, int length);
        [DllImport(User)] internal static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
        [DllImport(User)] internal static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

        [DllImport(Kernel, SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern bool CreateProcessW(string exe, IntPtr command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr env, string cwd,
            ref Startup startup, out Child child);
        [DllImport(Kernel)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport(Kernel)] internal static extern uint GetCurrentThreadId();
        [DllImport(Kernel)] internal static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
        [DllImport(Kernel, SetLastError = true)] internal static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport(Kernel)] internal static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport(Kernel, SetLastError = true)] internal static extern uint ResumeThread(IntPtr thread);
        [DllImport(Kernel, SetLastError = true)] internal static extern IntPtr CreateJobObjectW(IntPtr attrs, IntPtr name);
        [DllImport(Kernel, SetLastError = true)] internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport(Kernel)] internal static extern bool TerminateJobObject(IntPtr job, uint code);
        [DllImport(Kernel)] internal static extern bool SetInformationJobObject(IntPtr job, int type, IntPtr data, uint length);

        [DllImport(Gdi)] internal static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport(Gdi, SetLastError = true)] internal static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage,
            out IntPtr bits, IntPtr section, int offset);
        [DllImport(Gdi)] internal static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport(Gdi)] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport(Gdi)] internal static extern bool DeleteDC(IntPtr dc);
        [DllImport(Gdi)] internal static extern bool GdiFlush();
    }
}
