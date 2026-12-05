using System.Windows;
using System.Windows.Controls;

namespace CleanerApp;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        var s = AppState.Settings;
        QuarantinePathBox.Text = s.QuarantineRoot;
        RetentionBox.Text = s.RetentionDays.ToString();
        CapBox.Text = s.QuarantineCapGB.ToString("F0");
        TempAgeBox.Text = s.TempAgeHours.ToString("F0");
        LogAgeBox.Text = s.LogAgeDays.ToString("F0");
        BigFileBox.Text = s.BigFileThresholdMB.ToString();
        DryRunBox.IsChecked = s.DryRun;
        DarkBox.IsChecked = s.DarkTheme;
        ElevationBox.SelectedIndex = s.ElevationPolicy == "session" ? 1 : 0;
    }

    private void PickQuarantine_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择隔离区目录" };
        if (dlg.ShowDialog() == true) QuarantinePathBox.Text = dlg.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = AppState.Settings;
        s.QuarantineRoot = QuarantinePathBox.Text.Trim();
        if (int.TryParse(RetentionBox.Text, out var days)) s.RetentionDays = Math.Clamp(days, 1, 30);
        if (double.TryParse(CapBox.Text, out var cap) && cap > 0) s.QuarantineCapGB = cap;
        if (double.TryParse(TempAgeBox.Text, out var ta) && ta >= 0) s.TempAgeHours = ta;
        if (double.TryParse(LogAgeBox.Text, out var la) && la >= 0) s.LogAgeDays = la;
        if (long.TryParse(BigFileBox.Text, out var bf) && bf > 0) s.BigFileThresholdMB = bf;
        s.DryRun = DryRunBox.IsChecked == true;
        s.DarkTheme = DarkBox.IsChecked == true;
        s.ElevationPolicy = ElevationBox.SelectedIndex == 1 ? "session" : "ask";
        AppState.SaveSettings();
        SavedText.Text = "已保存。" + (AppState.QuarantineOnSystemDrive ? " 注意：隔离区在系统盘，移入不会立即释放空间。" : "");
    }
}
