using Microsoft.UI.Xaml;
using System.Threading;

namespace RemoteDesk.WinUI
{
    public partial class App : Application
    {
        private const string InstanceMutexName = @"Local\RemoteDesk.WinUI.Instance";
        private const string ActivateEventName = @"Local\RemoteDesk.WinUI.Activate";

        private MainWindow? _window;
        private Mutex? _instanceMutex;
        private EventWaitHandle? _activateEvent;
        private Thread? _activateThread;
        private int _activationPending;

        public App()
        {
            InitializeComponent();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            RemoteDesk.Log.Info("WinUI OnLaunched");

            _instanceMutex = new Mutex(true, InstanceMutexName, out bool firstInstance);
            if (!firstInstance)
            {
                SignalExistingInstance();
                Environment.Exit(0);
                return;
            }

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateThread = new Thread(ListenForActivation)
            {
                IsBackground = true,
                Name = "RemoteDesk activation"
            };
            _activateThread.Start();

            try
            {
                _window = new MainWindow();
                RemoteDesk.Log.Info("WinUI MainWindow created");
                if (Interlocked.Exchange(ref _activationPending, 0) != 0)
                    _window.ActivateFromSecondInstance();
                else if (!_window.StartHidden)
                    _window.Activate();
            }
            catch (Exception error)
            {
                RemoteDesk.Log.Exception(error, "WinUI OnLaunched");
                throw;
            }
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using EventWaitHandle handle = EventWaitHandle.OpenExisting(ActivateEventName);
                handle.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
        }

        private void ListenForActivation()
        {
            while (_activateEvent != null)
            {
                try
                {
                    if (!_activateEvent.WaitOne()) return;
                    if (_window == null)
                        Interlocked.Exchange(ref _activationPending, 1);
                    else
                        _window.DispatcherQueue.TryEnqueue(() => _window.ActivateFromSecondInstance());
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }
}

