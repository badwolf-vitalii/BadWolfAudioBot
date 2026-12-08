using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BadWolfAudioBot;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        string directory = Path.Combine(Path.GetTempPath(), "BadWolfAudioBot.UiTests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        var store = new SettingsStore(path);
        string? environmentToken = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN");
        Environment.SetEnvironmentVariable("DISCORD_BOT_TOKEN", null);
        const string dummy = "non-secret-ui-smoke-test-token";
        try
        {
            store.Save(new AppSettings { DarkTheme = true, ProtectedBotToken = SettingsStore.ProtectToken(dummy) });
            var app = new App();
            app.InitializeComponent();
            var window = new MainWindow(store);
            var password = Find<PasswordBox>(window, "TokenBox");
            var toggle = Find<Button>(window, "ThemeToggle");
            var source = Find<ComboBox>(window, "SourceBox");
            var slider = Find<Slider>(window, "VolumeSlider");
            var level = Find<ProgressBar>(window, "LevelBar");

            Check(password.Password == dummy, "saved token loaded into password field");
            Check(ColorOf(window.Background) == Color.FromRgb(0x10, 0x17, 0x22), "saved dark theme loaded");
            Check(!Find<Button>(window, "StartButton").IsEnabled, "start disabled offline");

            ApplyLayout(window);
            foreach (var control in new Control[] { password, source, slider, level, toggle })
                control.ApplyTemplate();
            Check(password.Template.FindName("PART_ContentHost", password) is not null, "password editor template");
            Check(source.Template.FindName("PART_Popup", source) is not null, "combo box template");
            Check(slider.Template.FindName("PART_Track", slider) is not null, "volume slider template");
            Check(level.Template.FindName("PART_Indicator", level) is not null, "level meter template");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(!store.Load().DarkTheme && ColorOf(window.Background) == Color.FromRgb(0xF3, 0xF5, 0xF9),
                "light theme applied and saved");
            Check(ColorOf(password.Foreground) == Color.FromRgb(0x18, 0x23, 0x38), "password text updates to light palette");
            Check(SettingsStore.ReadToken(store.Load()) == dummy, "theme switch preserves saved credential");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyLayout(window);
            Check(store.Load().DarkTheme && ColorOf(password.Foreground) == Color.FromRgb(0xE8, 0xED, 0xF6),
                "dark theme reapplied to controls");
            Find<Button>(window, "ForgetTokenButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(password.Password.Length == 0 && SettingsStore.ReadToken(store.Load()) is null, "forget removes saved token and clears field");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISCORD_BOT_TOKEN", environmentToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static T Find<T>(MainWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new Exception($"Missing UI element: {name}");

    private static void ApplyLayout(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(750, 580));
        root.Arrange(new Rect(0, 0, 750, 580));
        root.UpdateLayout();
    }

    private static Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }
}
