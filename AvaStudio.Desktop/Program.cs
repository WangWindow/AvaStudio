using System;
using System.IO;
using System.Threading.Tasks;
using AwAUI.Desktop;
using AvaStudio.Platform;
using AvaStudio.Services.Settings;
using AvaStudio.Services.Shell;

namespace AvaStudio.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrashLog(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog(e.Exception);
            e.SetObserved();
        };

        var settings = new AppSettingsService();
        if (!settings.MultiInstance && !SingleInstanceService.Initialize())
        {
            return SingleInstanceService.SendToPrimary(args) ? 0 : 1;
        }

        return AwAppBuilder.Create()
            .UseAppId("AvaStudio")
            .UseGpuRenderer(VideoOutputFactory.PreferGpuCompositor)
            .ConfigureHost((host, _) =>
            {
                host.EnableSynchronizationContext();
                host.Root.Images.MaxRetainedDecodedBytes = 32 * 1024 * 1024;
                host.Root.UnhandledError += error => WriteCrashLog(error.Exception);
            })
            .RunApplication(new App(settings, args), args);
    }

    private static void WriteCrashLog(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AvaStudio", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "crash.log"),
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 日志失败不能掩盖原始异常。
        }
    }
}
