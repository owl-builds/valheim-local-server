using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using ValheimServerPanel.Services;

namespace ValheimServerPanel
{
    public partial class App : Application
    {
        private SingleInstanceGuard? _instanceGuard;
        private BindingErrorTraceListener? _bindingListener;

        public static bool IsSelfTestMode { get; private set; }
        public static bool IsPublicPreviewsMode { get; private set; }
        public static bool HadUnhandledError { get; private set; }
        public static string? LastUnhandledError { get; private set; }
        public static List<string> BindingErrors { get; } = new();

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            foreach (string arg in e.Args)
            {
                if (string.Equals(arg, "--self-test", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "/self-test", StringComparison.OrdinalIgnoreCase))
                {
                    IsSelfTestMode = true;
                }
                else if (string.Equals(arg, "--public-previews", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "/public-previews", StringComparison.OrdinalIgnoreCase))
                {
                    IsPublicPreviewsMode = true;
                    IsSelfTestMode = true;
                }
            }

            // Single-Instance Guard (не конфликтует с --self-test)
            if (!IsSelfTestMode)
            {
                _instanceGuard = new SingleInstanceGuard();
                if (!_instanceGuard.IsPrimaryInstance)
                {
                    _instanceGuard.SignalFirstInstance();
                    _instanceGuard.Dispose();
                    _instanceGuard = null;
                    Shutdown(0);
                    return;
                }
            }
            else
            {
                // В режиме --self-test перехватываем все ошибки и предупреждения WPF BindingExpression
                _bindingListener = new BindingErrorTraceListener(BindingErrors);
                PresentationTraceSources.Refresh();
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning | SourceLevels.Error;
                PresentationTraceSources.DataBindingSource.Listeners.Add(_bindingListener);
            }

            DispatcherUnhandledException += (_, exArgs) =>
            {
                HadUnhandledError = true;
                LastUnhandledError = exArgs.Exception.ToString();
                WriteCrashLog(exArgs.Exception);
                if (IsSelfTestMode)
                {
                    exArgs.Handled = true;
                    Shutdown(1);
                }
            };

            AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
            {
                HadUnhandledError = true;
                if (exArgs.ExceptionObject is Exception ex)
                {
                    LastUnhandledError = ex.ToString();
                    WriteCrashLog(ex);
                }
            };

            var win = new MainWindow(IsSelfTestMode, IsPublicPreviewsMode);
            MainWindow = win;

            if (_instanceGuard != null)
            {
                _instanceGuard.SecondInstanceSignaled += () =>
                {
                    Dispatcher.BeginInvoke(() => win.RestoreFromTray());
                };
                _instanceGuard.StartListening();
            }

            win.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_bindingListener != null)
            {
                try { PresentationTraceSources.DataBindingSource.Listeners.Remove(_bindingListener); } catch { }
                _bindingListener.Dispose();
                _bindingListener = null;
            }
            _instanceGuard?.Dispose();
            _instanceGuard = null;
            base.OnExit(e);
        }

        private static void WriteCrashLog(Exception ex)
        {
            try
            {
                string logDir = Path.Combine(AppContext.BaseDirectory, "logs");
                Directory.CreateDirectory(logDir);
                string path = Path.Combine(logDir, "panel_error.log");
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}", new UTF8Encoding(false));
            }
            catch { }
        }

        private sealed class BindingErrorTraceListener : TraceListener
        {
            private readonly List<string> _target;
            private readonly StringBuilder _current = new();

            public BindingErrorTraceListener(List<string> target)
            {
                _target = target;
            }

            public override void Write(string? message)
            {
                if (!string.IsNullOrEmpty(message))
                    _current.Append(message);
            }

            public override void WriteLine(string? message)
            {
                if (!string.IsNullOrEmpty(message))
                    _current.Append(message);

                string full = _current.ToString().Trim();
                _current.Clear();
                if (!string.IsNullOrEmpty(full))
                {
                    lock (_target)
                    {
                        _target.Add(full);
                    }
                }
            }
        }
    }
}
