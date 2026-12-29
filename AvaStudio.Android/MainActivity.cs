using Android.App;
using Android.Content.PM;
using AwAUI;
using AwAUI.Android;
using AvaStudio.Services.Settings;

namespace AvaStudio.Android;

[Activity(
    Label = "AvaStudio",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
        | ConfigChanges.KeyboardHidden | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout
        | ConfigChanges.FontScale)]
public sealed class MainActivity : AwAUIActivity
{
    protected override AwAUI.UI.Application CreateApplication(AppHostContext context) =>
        new App(new AppSettingsService(), []);
}
