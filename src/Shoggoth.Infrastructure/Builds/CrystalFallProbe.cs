using System.Diagnostics;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Native = Shoggoth.Infrastructure.Builds.CrystalFallNative;

namespace Shoggoth.Infrastructure.Builds
{
    // Только одноразовый AppContainer. Отдельный рабочий стол и Job дополняют
    // ограниченный токен. Запуска с правами хоста при ошибке нет.
    internal sealed class CrystalFallProbe
    {
        private const int Width = 256, Height = 320;
        private const uint WaitTimeout = 258;
        private readonly CancellationToken _token;
        private readonly Action<string, int[]> _save;
        private Native.Child _child;
        private IntPtr _window;
        private IntPtr _job;
        private readonly object _jobGate = new object();
        private bool _timedOut;
        private string _phase = "запуск";
        public string Detail { get; private set; }
        public bool Passed { get; private set; }
        public bool Started { get; private set; }
        private bool _infrastructureFailure;
        public bool? RuntimeVerdict => Started && !_infrastructureFailure ? Passed : null;

        private CrystalFallProbe(CancellationToken token, Action<string, int[]> save)
        {
            _token = token;
            _save = save;
            Detail = "Проверка не завершена.";
        }

        public static CrystalFallProbe Check(string path, CancellationToken token, Action<string, int[]> save)
        {
            var probe = new CrystalFallProbe(token, save);
            // SetThreadDesktop нельзя вызывать на потоках с уже созданными окнами.
            var thread = new Thread(() =>
            {
                try { probe.Run(Path.GetFullPath(path)); }
                catch (Exception e)
                {
                    probe._infrastructureFailure = probe.Passed || e is not InvalidOperationException || probe._cleanupFailed;
                    probe.Passed = false;
                    probe.Detail = "Этап «" + probe._phase + "». " +
                        (probe.Started && e is InvalidOperationException ? e.Message :
                            "Ошибка изолированной проверки (" + e.GetType().Name + ", 0x" + e.HResult.ToString("X8") + ").");
                }
            });
            thread.IsBackground = true;
            using (token.Register(probe.Stop))
            {
                thread.Start();
                if (!thread.Join(20000))
                {
                    probe.Stop();
                    bool stopped = thread.Join(1500);
                    token.ThrowIfCancellationRequested();
                    return new CrystalFallProbe(token, save)
                    {
                        Started = probe.Started,
                        _infrastructureFailure = !stopped || probe._cleanupFailed,
                        Detail = "Тайм-аут проверки игры на этапе «" + probe._phase + "»."
                    };
                }
            }
            token.ThrowIfCancellationRequested();
            return probe;
        }

        private void Stop()
        {
            lock (_jobGate)
            {
                _timedOut = true;
                if (_job != IntPtr.Zero) Native.TerminateJobObject(_job, 1);
            }
        }

        private bool _cleanupFailed;

        private void Run(string path)
        {
            if (IntPtr.Size != 8) throw new InvalidOperationException("Нужен 64-битный процесс проверки.");
            _token.ThrowIfCancellationRequested();
            var name = "CrystalCheck" + Guid.NewGuid().ToString("N");
            var previous = Native.GetThreadDesktop(Native.GetCurrentThreadId());
            var box = new WindowsAppContainer();
            try
            {
                RunOnDesktop(path, name, previous, box);
            }
            finally
            {
                try { box.Dispose(); }
                catch { _cleanupFailed = true; _phase = "очистка AppContainer"; throw; }
            }
        }

        private void RunOnDesktop(string path, string name, IntPtr previous, WindowsAppContainer box)
        {
            var desk = box.CreateDesktop(name);
            try
            {
                if (!Native.SetThreadDesktop(desk)) throw NativeError("Подключение рабочего стола");
                StartAndCheck(path, name, desk, box);
            }
            finally
            {
                Native.SetThreadDesktop(previous);
                Native.CloseDesktop(desk);
            }
        }

        private static Exception NativeError(string action)
        {
            return new InvalidOperationException(action + ", ошибка Win32 " + Marshal.GetLastWin32Error());
        }

        private static void ConfigureJob(IntPtr job)
        {
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION Win64. Закрытие Job завершает
            // единственный разрешённый процесс. Лимит памяти — 512 МиБ.
            const int size = 144;
            var data = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, data, size);
                Marshal.WriteInt32(data, 16, 0x2108);
                Marshal.WriteInt64(data, 112, 512L * 1024 * 1024);
                Marshal.WriteInt32(data, 40, 1);
                if (!Native.SetInformationJobObject(job, 9, data, size))
                    throw new InvalidOperationException("Не удалось ограничить процесс проверки.");
                // Clipboard, system parameters, display, desktop switching, shutdown.
                Marshal.WriteInt32(data, 0, 0xDE);
                if (!Native.SetInformationJobObject(job, 4, data, 4))
                    throw new InvalidOperationException("Не удалось ограничить доступ к интерфейсу.");
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        private void StartAndCheck(string path, string name, IntPtr desk, WindowsAppContainer box)
        {
            var job = Native.CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            if (job == IntPtr.Zero) throw NativeError("Создание Job");
            try
            {
                ConfigureJob(job);
                _token.ThrowIfCancellationRequested();
                _child = box.LaunchSuspended(path, name, IntPtr.Zero);
                if (!Native.AssignProcessToJobObject(job, _child.Process)) throw NativeError("Назначение Job");
                lock (_jobGate)
                {
                    if (_timedOut) throw new OperationCanceledException();
                    _job = job;
                    if (Native.ResumeThread(_child.Thread) != 1) throw NativeError("Запуск потока");
                    Started = true;
                }
                _phase = "появление окна";
                WaitForWindow(desk);
                var summary = CheckFrames();
                _phase = "закрытие окна";
                Post(0x10, 0, 0); // WM_CLOSE
                if (Native.WaitForSingleObject(_child.Process, 3000) != 0)
                    throw new InvalidOperationException("Игра не завершилась за 3 секунды.");
                if (ExitCode() != 0) throw Exited();
                Passed = true;
                Detail = "Окно 256×320. " + summary + " Штатное закрытие с кодом 0.";
            }
            finally
            {
                Native.TerminateJobObject(job, 1);
                if (_child.Process != IntPtr.Zero)
                {
                    if (Native.WaitForSingleObject(_child.Process, 0) == WaitTimeout)
                        Native.TerminateProcess(_child.Process, 1);
                    Native.WaitForSingleObject(_child.Process, 1000);
                    Native.CloseHandle(_child.Thread);
                    Native.CloseHandle(_child.Process);
                }
                lock (_jobGate)
                {
                    _job = IntPtr.Zero;
                    Native.CloseHandle(job);
                }
            }
        }

        private uint ExitCode()
        {
            uint result;
            if (!Native.GetExitCodeProcess(_child.Process, out result)) throw NativeError("Код выхода");
            return result;
        }

        private Exception Exited()
        {
            var code = ExitCode();
            var prefix = _window == IntPtr.Zero ? "Процесс завершился до появления окна." : "Процесс завершился раньше времени.";
            return new InvalidOperationException(prefix + " Код 0x" + code.ToString("X8") + ".");
        }

        private void Wait(int milliseconds)
        {
            _token.ThrowIfCancellationRequested();
            if (Native.WaitForSingleObject(_child.Process, (uint)milliseconds) != WaitTimeout) throw Exited();
        }

        private void WaitForWindow(IntPtr desk)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 5000)
            {
                Wait(35);
                Native.EnumDesktopWindows(desk, FindWindow, IntPtr.Zero);
                if (_window != IntPtr.Zero) return;
            }
            throw new InvalidOperationException("Не найдено видимое окно CrystalFall размером 256×320 за 5 секунд.");
        }

        private bool FindWindow(IntPtr hwnd, IntPtr unused)
        {
            uint pid;
            Native.Rect rect;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid != _child.ProcessId || !Native.IsWindowVisible(hwnd)) return true;
            var text = new StringBuilder(128);
            Native.GetClassNameW(hwnd, text, text.Capacity);
            if (text.ToString() != "CrystalFall" || !Native.GetClientRect(hwnd, out rect) ||
                rect.Right != Width || rect.Bottom != Height) return true;
            _window = hwnd;
            return false;
        }

        private void Post(uint message, int key, int flags)
        {
            Wait(0);
            if (FindWindow(_window, IntPtr.Zero) || !Native.PostMessageW(_window, message, new IntPtr(key), new IntPtr(flags)))
            {
                Wait(20);
                throw new InvalidOperationException("Окно перестало принимать сообщения.");
            }
        }

        private void Press(int key)
        {
            Post(0x100, key, 1);
            Post(0x101, key, unchecked((int)0xC0000001));
            Wait(140);
        }

        private string CheckFrames()
        {
            return CrystalFallFrames.Verify(Capture, Press, Wait, value => _phase = value);
        }

        private int[] Capture(string label)
        {
            Wait(0);
            // Фильтр EnumDesktopWindows возвращает false при совпадении окна.
            if (FindWindow(_window, IntPtr.Zero))
                throw new InvalidOperationException("Игровое окно исчезло или изменило размер.");
            var dc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) throw NativeError("Создание DC");
            var bmi = new Native.BitmapInfo { Size = 40, Width = Width, Height = -Height, Planes = 1, BitCount = 32 };
            IntPtr bits;
            var bitmap = Native.CreateDIBSection(dc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            IntPtr old = IntPtr.Zero;
            try
            {
                if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) throw NativeError("Создание DIB");
                old = Native.SelectObject(dc, bitmap);
                if (old == IntPtr.Zero) throw NativeError("Подключение DIB");
                // PrintWindow переносит DC между процессами для WM_PRINTCLIENT.
                if (!Native.PrintWindow(_window, dc, 1))
                {
                    Wait(50);
                    throw new InvalidOperationException("Окно не ответило на запрос кадра.");
                }
                Wait(50);
                if (!Native.GdiFlush())
                    throw new InvalidOperationException("GDI не завершил вывод кадра.");
                var pixels = new int[Width * Height];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                for (int i = 0; i < pixels.Length; ++i) pixels[i] &= 0xffffff;
                _save(label, pixels);
                return pixels;
            }
            finally
            {
                if (old != IntPtr.Zero) Native.SelectObject(dc, old);
                if (bitmap != IntPtr.Zero) Native.DeleteObject(bitmap);
                Native.DeleteDC(dc);
            }
        }
    }
}
