using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WinPDF.Interop.Shell;

namespace WinPDF;

/// <summary>
/// Custom application entry point providing single-instance activation redirection
/// for both unpackaged and MSIX builds.
/// </summary>
public static class Program
{
    private const string MainInstanceKey = "WinPDF.Main";

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        bool isBypassSingleInstance = false;
        foreach (string arg in args)
        {
            string trimmed = arg.Trim('\"', ' ');
            if (string.Equals(trimmed, "--autotest", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "--ram-benchmark", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, TaskbarShellIntegration.NewWindowArgument, StringComparison.OrdinalIgnoreCase))
            {
                isBypassSingleInstance = true;
                break;
            }
        }

        if (!isBypassSingleInstance && DecideRedirection())
        {
            return;
        }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }

    private static bool DecideRedirection()
    {
        try
        {
            AppActivationArguments args = AppInstance.GetCurrent().GetActivatedEventArgs();
            AppInstance keyInstance = AppInstance.FindOrRegisterForKey(MainInstanceKey);

            if (keyInstance.IsCurrent)
            {
                keyInstance.Activated += OnAppInstanceActivated;
                return false;
            }

            RedirectActivationTo(args, keyInstance);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RedirectActivationTo(AppActivationArguments args, AppInstance keyInstance)
    {
        using SemaphoreSlim redirectEvent = new(0, 1);
        _ = Task.Run(() =>
        {
            try
            {
                keyInstance.RedirectActivationToAsync(args).AsTask().Wait();
            }
            catch
            {
            }
            finally
            {
                redirectEvent.Release();
            }
        });

        redirectEvent.Wait(TimeSpan.FromSeconds(5));
    }

    private static void OnAppInstanceActivated(object? sender, AppActivationArguments args)
    {
        try
        {
            if (Application.Current is App app)
            {
                app.HandleExternalActivation(args);
            }
        }
        catch
        {
        }
    }
}
