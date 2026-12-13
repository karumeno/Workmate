using System.Text;

namespace Workmate;

internal static class LegacyDatabaseImportWindow
{
    internal static int Run(string[] arguments)
    {
        if (arguments.Length > 0)
        {
            if (Console.IsOutputRedirected)
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), Encoding.UTF8) { AutoFlush = true });
            if (Console.IsErrorRedirected)
                Console.SetError(new StreamWriter(Console.OpenStandardError(), Encoding.UTF8) { AutoFlush = true });
            try
            {
                if (arguments.Length != 1) throw new ArgumentException("请提供旧数据文件夹路径。此模式只检查兼容性。");
                Console.WriteLine(LegacyDatabaseImport.GetExistingDataRoot(arguments[0]));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        ApplicationConfiguration.Initialize();
        using var window = new Form
        {
            Text = "接入 EmailKnowledge 数据和设置",
            StartPosition = FormStartPosition.CenterScreen,
            MinimumSize = new Size(630, 200),
            ClientSize = new Size(650, 185)
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        const string knownRoot = @"E:\EmailKnowledge";
        var source = new TextBox { Dock = DockStyle.Fill, Text = Directory.Exists(knownRoot) ? knownRoot : "" };
        var browse = new Button { AutoSize = true, Text = "选择旧数据文件夹…" };
        var status = new Label { Dock = DockStyle.Fill, Text = "直接沿用旧数据目录的邮件、附件及现存设置。请先退出正在运行的 EmailKnowledge。" };
        var connect = new Button { AutoSize = true, Text = "接入整个旧数据目录" };
        var browseSettings = new Button { AutoSize = true, Text = "选择另外保存的旧设置…" };
        string? settingsRoot = null;
        layout.Controls.Add(source, 0, 0);
        layout.Controls.Add(browse, 1, 0);
        layout.Controls.Add(status, 0, 1);
        layout.SetColumnSpan(status, 2);
        layout.Controls.Add(connect, 0, 2);
        layout.Controls.Add(browseSettings, 1, 2);
        window.Controls.Add(layout);
        window.AcceptButton = connect;

        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog
            {
                Description = "选择包含 Data 和 Attachment 的 EmailKnowledge 文件夹",
                UseDescriptionForTitle = true,
                SelectedPath = source.Text
            };
            if (picker.ShowDialog(window) == DialogResult.OK) source.Text = picker.SelectedPath;
        };
        browseSettings.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog
            {
                Description = "选择另外保存的旧设置目录，接入时只补齐缺失的文件",
                UseDescriptionForTitle = true
            };
            if (picker.ShowDialog(window) != DialogResult.OK) return;
            settingsRoot = picker.SelectedPath;
            status.Text = "待补齐的旧设置目录：" + settingsRoot;
        };
        connect.Click += (_, _) =>
        {
            try
            {
                var root = LegacyDatabaseImport.GetExistingDataRoot(source.Text.Trim());
                var restored = settingsRoot is null ? 0 : LegacyDatabaseImport.RestoreMissingSettings(settingsRoot, root);
                LauncherSettingsStore.Save(root);
                var settings = LegacyDatabaseImport.FindSettings(root);
                status.Text = $"已接入 {root}，找到 {settings.Count} 个设置文件，补齐 {restored} 个。请重启 Workmate。";
                if (!settings.Contains(@"Runtime\imap-profile.bin"))
                    status.Text += "\r\n当前目录缺少邮箱账户凭据，可从旧设置补齐或在 Workmate 重新登录。";
            }
            catch (Exception ex)
            {
                MessageBox.Show(window, ex.Message, window.Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        Application.Run(window);
        return 0;
    }
}
