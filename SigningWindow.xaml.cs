using System.IO;
using System.Windows;
using CarTool.Services;
using Microsoft.Win32;

namespace CarTool;

public partial class SigningWindow : Window
{
    private readonly ApkService apk;
    private readonly PackageItem item;
    private readonly Action<string> log;
    private bool busy;
    internal string? ResultFile { get; private set; }
    private bool CanSign => item.Package is not (PackageLibrary.OfficialPackage or ClusterRelease.Package);
    internal ToolLocations Locations => new(JavaHome.Text.Trim(), BuildTools.Text.Trim());

    internal SigningWindow(ApkService apk, PackageItem item, ToolLocations locations, AppState state, Action<string> log)
    {
        this.apk = apk;
        this.item = item;
        this.log = log;
        InitializeComponent();
        WindowAppearance.UseDarkTitleBar(this);
        SourceName.Text = item.Name;
        SourceName.ToolTip = item.Path;
        JavaHome.Text = locations.JavaHome ?? state.Setting("java_home") ?? "";
        BuildTools.Text = locations.BuildTools ?? state.Setting("build_tools") ?? "";
        SubmitButton.IsEnabled = CreateButton.IsEnabled = CanSign;
        Closing += (_, args) => { if (busy) args.Cancel = true; };
    }

    private void KeyFileClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "签名仓库 (*.jks;*.keystore;*.p12;*.pfx)|*.jks;*.keystore;*.p12;*.pfx|所有文件|*.*" };
        if (picker.ShowDialog(this) == true) KeyFile.Text = picker.FileName;
    }

    private void ChooseFolder(System.Windows.Controls.TextBox field)
    {
        var picker = new OpenFolderDialog { Title = "选择工具目录" };
        if (picker.ShowDialog(this) == true) field.Text = picker.FolderName;
    }

    private void JavaHomeClick(object sender, RoutedEventArgs e) => ChooseFolder(JavaHome);
    private void BuildToolsClick(object sender, RoutedEventArgs e) => ChooseFolder(BuildTools);

    private async Task<bool> Run(string message, Func<Task> action)
    {
        if (busy) return false;
        busy = true;
        CloseButton.IsEnabled = SubmitButton.IsEnabled = CreateButton.IsEnabled = VerifyButton.IsEnabled = false;
        Fields.IsEnabled = false;
        Progress.Text = message;
        try { await action(); return true; }
        catch (Exception error) { Progress.Text = error.Message; log(error.Message); return false; }
        finally
        {
            busy = false;
            CloseButton.IsEnabled = VerifyButton.IsEnabled = Fields.IsEnabled = true;
            SubmitButton.IsEnabled = CreateButton.IsEnabled = CanSign;
        }
    }

    private async void CreateClick(object sender, RoutedEventArgs e)
    {
        if (busy || !CanSign) return;
        if (Alias.Text.Trim().Length == 0 || StorePassword.Password.Length < 6)
        {
            Progress.Text = "请先填写别名和至少 6 位的仓库密码。";
            return;
        }
        var picker = new SaveFileDialog { FileName = "release.p12", Filter = "PKCS12 签名仓库 (*.p12)|*.p12" };
        if (picker.ShowDialog(this) != true) return;
        var key = new SigningKey(picker.FileName, Alias.Text.Trim(), StorePassword.Password, "");
        var tools = Locations;
        if (await Run("正在创建密钥仓库…", () => apk.CreateKey(key, tools)))
        {
            KeyFile.Text = picker.FileName;
            KeyPassword.Clear();
            Progress.Text = "已创建密钥仓库，可继续生成签名 APK。";
        }
    }

    private async void SignClick(object sender, RoutedEventArgs e)
    {
        if (busy || !CanSign) return;
        var key = new SigningKey(KeyFile.Text.Trim(), Alias.Text.Trim(), StorePassword.Password, KeyPassword.Password);
        if (!File.Exists(key.File) || key.Alias.Length == 0 || key.StorePassword.Length == 0)
        {
            Progress.Text = "请选择签名仓库，并填写别名和仓库密码。";
            return;
        }
        var picker = new SaveFileDialog { FileName = Path.GetFileNameWithoutExtension(item.Name) + "-signed.apk",
            Filter = "Android 安装包 (*.apk)|*.apk" };
        if (picker.ShowDialog(this) != true) return;
        var tools = Locations;
        if (await Run("正在对齐、签名并验证 APK…", () => apk.Sign(item, picker.FileName, key, tools, log)))
        {
            ResultFile = picker.FileName;
            StorePassword.Clear();
            KeyPassword.Clear();
            DialogResult = true;
        }
    }

    private async void VerifyClick(object sender, RoutedEventArgs e)
    {
        var tools = Locations;
        if (await Run("正在验证现有 APK 签名…", () => apk.Verify(item, tools)))
        {
            ResultFile = item.Path;
            StorePassword.Clear();
            KeyPassword.Clear();
            DialogResult = true;
        }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
