using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MuteMaster.Core.Meetings
{
    /// <summary>One application currently capturing from a microphone.</summary>
    public sealed record MicUser(int ProcessId, string ExecutablePath, string DisplayName);

    /// <summary>
    /// Reports which applications are holding a microphone open.
    ///
    /// Driven by WASAPI capture sessions rather than the CapabilityAccessManager
    /// registry: sessions are a documented API, carry real process ids, and
    /// report live Active/Inactive state, so there are no stale entries left
    /// behind by a crashed process and no executable paths to un-mangle.
    /// </summary>
    public static class MicUsageWatcher
    {
        private const int PollIntervalMs = 1500;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private static readonly object _gate = new();
        private static Thread? _thread;
        private static ManualResetEventSlim? _stop;
        private static bool _running;

        private static readonly Dictionary<int, string> _nameCache = new();

        public static event Action<IReadOnlyList<MicUser>>? UsersChanged;

        public static IReadOnlyList<MicUser> Current { get; private set; } = Array.Empty<MicUser>();

        public static void Start()
        {
            lock (_gate)
            {
                if (_running) return;
                _running = true;
                _stop = new ManualResetEventSlim(false);
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "MuteMaster.MicUsage"
                };
                _thread.Start();
            }
        }

        public static void Stop()
        {
            Thread? thread;
            lock (_gate)
            {
                if (!_running) return;
                _running = false;
                _stop?.Set();
                thread = _thread;
                _thread = null;
            }

            try { thread?.Join(2000); } catch { }
            lock (_gate)
            {
                try { _stop?.Dispose(); } catch { }
                _stop = null;
            }

            if (Current.Count > 0)
            {
                Current = Array.Empty<MicUser>();
                UsersChanged?.Invoke(Current);
            }
        }

        private static void Loop()
        {
            var stop = _stop;
            if (stop == null) return;

            // One enumerator for the life of the watcher; devices are opened and
            // disposed per sweep so their session managers do not accumulate.
            MMDeviceEnumerator? enumerator = null;
            try { enumerator = new MMDeviceEnumerator(); } catch { return; }

            try
            {
                while (_running)
                {
                    try
                    {
                        var users = Scan(enumerator);
                        if (!SameAsCurrent(users))
                        {
                            Current = users;
                            UsersChanged?.Invoke(users);
                        }
                    }
                    catch { }

                    if (stop.Wait(PollIntervalMs)) return;
                }
            }
            finally
            {
                try { enumerator.Dispose(); } catch { }
            }
        }

        private static List<MicUser> Scan(MMDeviceEnumerator enumerator)
        {
            var found = new List<MicUser>();
            var seen = new HashSet<int>();
            int self = Environment.ProcessId;

            // Every active capture endpoint, not just the selected one: an app
            // may well be recording from a different microphone.
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    if (sessions == null) continue;

                    for (int i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            var session = sessions[i];
                            if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                            if (session.IsSystemSoundsSession) continue;

                            int pid = (int)session.GetProcessID;
                            if (pid <= 0) continue;

                            // MuteMaster's own level metering opens a capture
                            // stream; listing ourselves would be nonsense.
                            if (pid == self) continue;
                            if (!seen.Add(pid)) continue;

                            string path = GetProcessPath(pid);
                            found.Add(new MicUser(pid, path, GetDisplayName(pid, path)));
                        }
                        catch { }
                    }
                }
                catch { }
                finally { try { device.Dispose(); } catch { } }
            }

            found.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            return found;
        }

        private static bool SameAsCurrent(List<MicUser> users)
        {
            var current = Current;
            if (current.Count != users.Count) return false;
            for (int i = 0; i < users.Count; i++)
                if (current[i].ProcessId != users[i].ProcessId) return false;
            return true;
        }

        /// <summary>
        /// QueryFullProcessImageName rather than Process.MainModule, which
        /// throws when the target process is a different bitness.
        /// </summary>
        private static string GetProcessPath(int pid)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (handle == IntPtr.Zero) return string.Empty;

                int size = 1024;
                var builder = new StringBuilder(size);
                return QueryFullProcessImageName(handle, 0, builder, ref size)
                    ? builder.ToString()
                    : string.Empty;
            }
            catch { return string.Empty; }
            finally { if (handle != IntPtr.Zero) try { CloseHandle(handle); } catch { } }
        }

        private static string GetDisplayName(int pid, string path)
        {
            lock (_nameCache)
            {
                if (_nameCache.TryGetValue(pid, out var cached)) return cached;
            }

            string name = string.Empty;
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    name = info.FileDescription ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) name = info.ProductName ?? string.Empty;
                }
                catch { }

                if (string.IsNullOrWhiteSpace(name))
                {
                    try { name = System.IO.Path.GetFileNameWithoutExtension(path); } catch { }
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                try { name = Process.GetProcessById(pid).ProcessName; } catch { name = $"Process {pid}"; }
            }

            lock (_nameCache)
            {
                // Process ids are recycled, so this cache is bounded and cleared
                // rather than trusted indefinitely.
                if (_nameCache.Count > 64) _nameCache.Clear();
                _nameCache[pid] = name;
            }
            return name;
        }
    }
}
