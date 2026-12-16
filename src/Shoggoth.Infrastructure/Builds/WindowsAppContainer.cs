using System;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Native = Shoggoth.Infrastructure.Builds.CrystalFallNative;

namespace Shoggoth.Infrastructure.Builds
{
    /// <summary>Одноразовый профиль Windows. Процесс до возврата из LaunchSuspended не исполняется.</summary>
    internal sealed class WindowsAppContainer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] struct Extended
        {
            public Native.Startup Startup;
            public IntPtr Attributes;
        }

        [StructLayout(LayoutKind.Sequential)] struct Caps
        {
            public IntPtr Sid, Capabilities;
            public int Count, Reserved;
        }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int CreateAppContainerProfile(string name, string title, string description, IntPtr caps, int count, out IntPtr sid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int DeleteAppContainerProfile(string name);
        [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, UIntPtr key, IntPtr value, UIntPtr size, IntPtr previous, IntPtr result);
        [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern bool CreateProcessW(string exe, IntPtr cmd, IntPtr pa, IntPtr ta, bool inherit, int flags,
            IntPtr env, string cwd, ref Extended info, out Native.Child child);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string descriptor, int revision, out IntPtr security, IntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);
        [StructLayout(LayoutKind.Sequential)] struct Attr
        {
            public int Size;
            public IntPtr Security;
            public int Inherit;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateDirectoryW(string path, IntPtr attrs);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int length, out int used);
        [DllImport("advapi32.dll")] static extern bool EqualSid(IntPtr a, IntPtr b);

        private readonly string name = "CrystalCheck." + Guid.NewGuid().ToString("N");
        private IntPtr sid;
        private string desktopName = "", stage = "", profileSid = "", ownerSid = "";
        private bool disposed;

        internal IntPtr CreateDesktop(string desktop)
        {
            if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) throw new PlatformNotSupportedException();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sid != IntPtr.Zero || desktop.Length < 32 || !Guid.TryParseExact(desktop[^32..], "N", out _) ||
                desktop.IndexOfAny(['\\', '/', '\0']) >= 0)
                throw new InvalidOperationException("Нужно новое имя отдельного рабочего стола.");
            using var who = WindowsIdentity.GetCurrent();
            ownerSid = who.User?.Value ?? throw new InvalidOperationException("Не определён SID владельца.");
            int hr = CreateAppContainerProfile(name, name, name, IntPtr.Zero, 0, out var created);
            if (hr != 0) throw new InvalidOperationException($"Не создан временный профиль AppContainer (0x{hr:X8}).");
            sid = created;
            profileSid = new SecurityIdentifier(sid).Value;
            // Метка Low и разрешения задаются при создании только этого рабочего стола.
            // Нет переключения, хуков, доступа к рабочему столу пользователя.
            var sddl = $"D:P(A;;GA;;;{ownerSid})(A;;0x200C3;;;{profileSid})S:(ML;;NW;;;LW)";
            var result = WithSecurity(sddl, attrs =>
            {
                var handle = Native.CreateDesktopW(desktop, IntPtr.Zero, IntPtr.Zero, 0, 0xf01ff, attrs);
                if (handle == IntPtr.Zero) throw Error("CreateDesktopW");
                return handle;
            });
            desktopName = desktop;
            return result;
        }

        private static IntPtr WithSecurity(string descriptor, Func<IntPtr, IntPtr> create)
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(descriptor, 1, out var sd, IntPtr.Zero))
                throw Error("Security descriptor");
            IntPtr mem = IntPtr.Zero;
            try
            {
                int size = Marshal.SizeOf<Attr>();
                mem = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(new Attr { Size = size, Security = sd }, mem, false);
                return create(mem);
            }
            finally { Marshal.FreeHGlobal(mem); LocalFree(sd); }
        }

        private string CopyExecutable(string source)
        {
            var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, name);
            // Новая папка рядом с исходным EXE в scratch. Без изменения ACL родителя.
            // У AppContainer только чтение и исполнение, наследование только для файла.
            WithSecurity($"D:P(A;OICI;FA;;;{ownerSid})(A;OI;FRFX;;;{profileSid})", attrs =>
            {
                if (!CreateDirectoryW(directory, attrs)) throw Error("CreateDirectoryW");
                return IntPtr.Zero;
            });
            stage = directory;
            string exe = Path.Combine(stage, "window.exe");
            using var src = File.OpenRead(source);
            using var dst = new FileStream(exe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
            return exe;
        }

        internal Native.Child LaunchSuspended(string source, string desktop, IntPtr env)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (desktopName.Length == 0 || desktop != desktopName || stage.Length != 0)
                throw new InvalidOperationException("Ожидается одноразовый запуск на собственном рабочем столе.");

            // Не передавать окружение родителя. Windows требует пути профиля
            // для подготовки AppContainer, одного SystemRoot недостаточно.
            var block = "APPDATA=" + Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) +
                "\0LOCALAPPDATA=" + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) +
                "\0SystemRoot=" + Environment.GetFolderPath(Environment.SpecialFolder.Windows) +
                "\0USERPROFILE=" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\0\0";
            string exe = CopyExecutable(source);
            var minimal = Marshal.StringToHGlobalUni(block);
            Native.Child child;
            try { child = CreateSuspended(exe, minimal); }
            finally { Marshal.FreeHGlobal(minimal); }
            try
            {
                VerifyToken(child.Process);
                return child; // Вызывающий назначает Job до ResumeThread.
            }
            catch
            {
                Native.TerminateProcess(child.Process, 1);
                Native.WaitForSingleObject(child.Process, 2000);
                Native.CloseHandle(child.Thread);
                Native.CloseHandle(child.Process);
                throw;
            }
        }

        private void VerifyToken(IntPtr process)
        {
            if (!OpenProcessToken(process, 8, out var token)) throw Error("OpenProcessToken");
            IntPtr data = IntPtr.Zero;
            try
            {
                const int size = 256;
                data = Marshal.AllocHGlobal(size);
                // TokenIsAppContainer (BOOL), TokenCapabilities (TOKEN_GROUPS),
                // TokenAppContainerSid (TOKEN_APPCONTAINER_INFORMATION).
                if (!GetTokenInformation(token, 29, data, size, out int used) || used != 4 ||
                    Marshal.ReadInt32(data) != 1 ||
                    !GetTokenInformation(token, 30, data, size, out used) || used < 4 ||
                    Marshal.ReadInt32(data) != 0 ||
                    !GetTokenInformation(token, 31, data, size, out used) || used < IntPtr.Size ||
                    Marshal.ReadIntPtr(data) == IntPtr.Zero || !EqualSid(Marshal.ReadIntPtr(data), sid))
                    throw new InvalidOperationException("Не подтверждён токен AppContainer без capabilities.");
            }
            finally { Marshal.FreeHGlobal(data); Native.CloseHandle(token); }
        }

        private Native.Child CreateSuspended(string exe, IntPtr env)
        {
            UIntPtr bytes = UIntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
            if (bytes == UIntPtr.Zero) throw Error("Attribute list size");
            IntPtr list = Marshal.AllocHGlobal(checked((int)bytes.ToUInt64()));
            IntPtr value = IntPtr.Zero;
            bool initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref bytes)) throw Error("Attribute list init");
                initialized = true;
                int size = Marshal.SizeOf<Caps>();
                value = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(new Caps { Sid = sid }, value, false);
                if (!UpdateProcThreadAttribute(list, 0, new UIntPtr(0x20009u), value, (UIntPtr)size, IntPtr.Zero, IntPtr.Zero))
                    throw Error("Security capabilities");
                var info = new Extended
                {
                    Startup = new Native.Startup { Size = Marshal.SizeOf<Extended>(), Desktop = desktopName },
                    Attributes = list
                };
                // EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED
                if (!CreateProcessW(exe, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, false,
                    0x80404, env, stage, ref info, out var child)) throw Error("AppContainer CreateProcessW");
                return child;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(value);
                Marshal.FreeHGlobal(list);
            }
        }

        private static Exception Error(string context)
        {
            int code = Marshal.GetLastWin32Error();
            return new Win32Exception(code, context + " Win32 " + code);
        }

        // Вызывать после завершения дочернего процесса и закрытия Job и Desktop.
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (sid == IntPtr.Zero) return;
            try
            {
                FreeSid(sid);
                int hr = DeleteAppContainerProfile(name);
                if (hr != 0)
                    throw new InvalidOperationException($"Не удалён временный профиль AppContainer {name} (0x{hr:X8}).");
            }
            finally
            {
                if (stage.Length != 0)
                {
                    // Сразу после выхода EXE может быть временно открыт без FileShare.Delete.
                    // Повторяем только очистку собственной копии, без нового запуска.
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            File.Delete(Path.Combine(stage, "window.exe"));
                            Directory.Delete(stage);
                            break;
                        }
                        catch (Exception ex) when (attempt < 12 &&
                            ex is IOException or UnauthorizedAccessException &&
                            (ex.HResult & 0xFFFF) is 5 or 32 or 33 or 145)
                        {
                            System.Threading.Thread.Sleep(Math.Min(50 << attempt, 400));
                        }
                    }
                }
            }
        }
    }
}
