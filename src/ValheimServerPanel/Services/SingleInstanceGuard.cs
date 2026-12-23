using System;
using System.Threading;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Защита от запуска второго экземпляра ValheimServerPanel.exe (Mutex + EventWaitHandle).
    /// При повторном запуске мгновенно будит уже работающее окно из системного трея.
    /// </summary>
    public sealed class SingleInstanceGuard : IDisposable
    {
        private const string MutexName = @"Local\ValheimServerPanel_SingleInstance_v1";
        private const string WakeEventName = @"Local\ValheimServerPanel_WakeUpEvent_v1";

        private readonly Mutex _mutex;
        private readonly EventWaitHandle _wakeEvent;
        private readonly ManualResetEventSlim _stopEvent = new(false);
        private Thread? _listenerThread;
        private bool _disposed;

        public bool IsPrimaryInstance { get; }

        public event Action? SecondInstanceSignaled;

        public SingleInstanceGuard()
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            IsPrimaryInstance = createdNew;
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        }

        public void SignalFirstInstance()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch { }
        }

        public void StartListening()
        {
            if (!IsPrimaryInstance || _listenerThread != null) return;

            _listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "ValheimPanel_SingleInstanceListener"
            };
            _listenerThread.Start();
        }

        private void ListenLoop()
        {
            var handles = new WaitHandle[] { _wakeEvent, _stopEvent.WaitHandle };
            while (!_disposed)
            {
                try
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                    {
                        SecondInstanceSignaled?.Invoke();
                    }
                    else
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _stopEvent.Set(); } catch { }
            try { _listenerThread?.Join(300); } catch { }
            try { _wakeEvent.Dispose(); } catch { }
            try { _stopEvent.Dispose(); } catch { }
            try
            {
                if (IsPrimaryInstance) _mutex.ReleaseMutex();
            }
            catch { }
            try { _mutex.Dispose(); } catch { }
        }
    }
}
