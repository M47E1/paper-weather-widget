using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PaperWeatherWidget.UI;

namespace PaperWeatherWidget
{
    internal static class Program
    {
        private const string SingleInstanceMutexPrefix = "Local\\PaperWeatherWidget_v4_SingleInstance_";

        internal static string BuildSingleInstanceMutexName()
        {
            var sid = "default";
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (identity != null && identity.User != null && !String.IsNullOrWhiteSpace(identity.User.Value))
                    {
                        sid = identity.User.Value;
                    }
                }
            }
            catch
            {
            }
            return SingleInstanceMutexPrefix + sid;
        }

        [STAThread]
        private static void Main(string[] args)
        {
            // A compact 2D desktop weather card does not need a ~110MB DirectX 9 GPU shader pool.
            // SoftwareOnly rendering cuts Private Memory drastically while keeping crisp vector UI.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            var options = LaunchOptions.Parse(args);
#if ENABLE_RENDER_SHOTS
            var useMutex = String.IsNullOrWhiteSpace(options.RenderShotsDir) && options.HoldOpenMs <= 0;
#else
            var useMutex = options.HoldOpenMs <= 0;
#endif

            Mutex mutex = null;
            try
            {
                if (useMutex)
                {
                    var mutexName = BuildSingleInstanceMutexName();
                    var createdNew = false;
                    try
                    {
                        MutexSecurity security = null;
                        try
                        {
                            using (var identity = WindowsIdentity.GetCurrent())
                            {
                                if (identity != null && identity.User != null)
                                {
                                    security = new MutexSecurity();
                                    security.AddAccessRule(new MutexAccessRule(identity.User, MutexRights.FullControl, AccessControlType.Allow));
                                }
                            }
                        }
                        catch
                        {
                            security = null;
                        }

                        mutex = security != null
                            ? new Mutex(true, mutexName, out createdNew, security)
                            : new Mutex(true, mutexName, out createdNew);

                        if (!createdNew)
                        {
                            mutex.Dispose();
                            mutex = null;
                            return;
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        MessageBox.Show(
                            "Paper Weather Widget cannot acquire its single-instance lock because access to the local lock object was denied.",
                            "Paper Weather Widget",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        return;
                    }
                }

                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnMainWindowClose
                };
                var window = new MainWindow(options);
                app.Run(window);
            }
            finally
            {
                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    mutex.Dispose();
                }
            }
        }
    }
}
