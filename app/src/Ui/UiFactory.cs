using System;
using System.Windows;
using System.Windows.Threading;

namespace Ddo.Ui
{
    /// <summary>The Ui package's one entry point (CONTRACTS.md section 13).</summary>
    public static class UiFactory
    {
        /// <summary>
        /// Creates the WPF Application and the main window on the calling thread (which must be an
        /// STA thread), runs until the window closes, and returns the process exit code. The window
        /// talks only to the controller; controller.Shutdown() is called once when the window closes.
        /// </summary>
        public static int Run(IAppController controller)
        {
            return Run(controller, null);
        }

        /// <summary>
        /// The same, with a test hook: when script is not null the window uses a private in-memory
        /// clipboard, and script is called once on its own background thread after the window has
        /// loaded, with a driver that presses, types and reads the real window. Players never get here.
        /// </summary>
        public static int Run(IAppController controller, Action<IUiDriver> script)
        {
            if (controller == null) throw new ArgumentNullException("controller");
            if (System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.STA)
            {
                throw new InvalidOperationException("UiFactory.Run must be called on an STA thread (put [STAThread] on Main).");
            }
            Application app = Application.Current ?? new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            MemoryClipboard scriptClipboard = script != null ? new MemoryClipboard() : null;
            MainWindow window = new MainWindow(controller, scriptClipboard);
            if (script != null)
            {
                // A scripted window must not steal the focus from whatever the PC's owner is doing.
                window.ShowActivated = false;
                window.Loaded += delegate
                {
                    WindowDriver driver = new WindowDriver(window, scriptClipboard);
                    System.Threading.Thread runner = new System.Threading.Thread(delegate()
                    {
                        try
                        {
                            script(driver);
                        }
                        catch (Exception)
                        {
                            // The script reports its own failures; a broken script must still end the run.
                            driver.Close();
                        }
                    });
                    runner.IsBackground = true;
                    runner.Name = "ddo-ui-script";
                    runner.Start();
                };
            }
            DispatcherUnhandledExceptionEventHandler onError = delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                // One broken page must not take the room (and seven friends' race) down with it.
                e.Handled = true;
                LastWindowError = e.Exception == null ? "unknown" : e.Exception.GetType().Name + " at " + FirstFrame(e.Exception);
                WindowErrors++;
                try
                {
                    window.Shell.Toast(UiMessageKind.Error, UiTexts.WindowProblem);
                }
                catch (Exception)
                {
                }
            };
            app.DispatcherUnhandledException += onError;
            try
            {
                app.Run(window);
            }
            finally
            {
                app.DispatcherUnhandledException -= onError;
            }
            return 0;
        }

        /// <summary>How many page errors the window swallowed (so the app can write them to its log).</summary>
        public static volatile int WindowErrors;
        /// <summary>The last swallowed page error: its type and where it happened (no message text).</summary>
        public static volatile string LastWindowError;

        private static string FirstFrame(Exception e)
        {
            try
            {
                System.Diagnostics.StackTrace trace = new System.Diagnostics.StackTrace(e, false);
                if (trace.FrameCount == 0) return "?";
                System.Reflection.MethodBase m = trace.GetFrame(0).GetMethod();
                return (m.DeclaringType == null ? "?" : m.DeclaringType.Name) + "." + m.Name;
            }
            catch (Exception)
            {
                return "?";
            }
        }
    }
}
