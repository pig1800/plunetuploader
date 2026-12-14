using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("PlunetUploader.Tests")]

namespace PlunetUploader;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("unobserved task exception", e.Exception);
            e.SetObserved();
        };
        Application.Run(new MainForm());
    }

    static void Report(Exception? e)
    {
        Log.Error("unhandled exception", e);
        MessageBox.Show($"{e?.GetType().Name}: {e?.Message}\n\nDetails are in {AppPaths.LogFile}", "Unexpected error",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
