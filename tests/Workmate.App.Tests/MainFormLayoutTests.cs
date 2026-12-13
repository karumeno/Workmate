using System.Drawing;
using System.Windows.Forms;
using Xunit;

namespace Workmate;

public sealed class MainFormLayoutTests
{
    [Theory]
    [InlineData(800, 1F)]
    [InlineData(1000, 1.5F)]
    [InlineData(1200, 2F)]
    [InlineData(1200, 2.5F)]
    public void HiddenActivityAreaKeepsStatusCloseToTasks(int width, float textScale)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            MainForm? form = null;
            try
            {
                var paths = new LocalPaths(Path.Combine(Path.GetTempPath(), "workmate-layout-no-data"));
                var store = new MailStore(paths);
                var profiles = new ProtectedProfileStore(paths);
                form = new MainForm(paths, store, new ImapScheduler(store, profiles),
                    new WorkspaceImports(paths, store, profiles, new(paths, store), new(paths, store)));
                var content = form.Controls.OfType<TableLayoutPanel>().Single();
                var tasks = (TableLayoutPanel)content.GetControlFromPosition(0, 1)!;
                var status = (LinkLabel)content.GetControlFromPosition(0, 2)!;
                foreach (var label in tasks.Controls.OfType<Label>())
                {
                    label.Font = new Font(label.Font.FontFamily, 11F * textScale);
                    label.Text = "附件文字解析 7,362 / 11,465 个 等待 146 失败 1,001 电脑空闲时处理";
                }
                status.Font = new Font(status.Font.FontFamily, 10F * textScale);
                status.Text = "邮件库位置：C:\\Users\\example\\Workmate\r\n邮件库更新到 2026-09-08 09:34:01";
                form.ClientSize = new Size(width, form.ClientSize.Height);
                form.PerformLayout();
                content.PerformLayout();
                Assert.InRange(status.Top - tasks.Bottom, 0, 16);
                Assert.Single(status.Links.Cast<LinkLabel.Link>());
                Assert.Equal(3, content.RowCount);
                Assert.False(form.MaximizeBox);
                var menu = form.Controls.OfType<MenuStrip>().Single();
                Assert.Equal("打开 Workmate", Assert.Single(menu.Items.Cast<ToolStripItem>()).Text);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (form is not null)
                {
                    foreach (var name in new[] { "_trayIcon", "_dashboardTimer" })
                        (typeof(MainForm).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(form) as IDisposable)?.Dispose();
                    form.Dispose();
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Layout did not complete.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
