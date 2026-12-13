using Microsoft.Win32;

namespace Workmate;

internal static class ResponsiveFormLayout
{
    private const int ScreenMargin = 16;

    internal static int ScaleFrom96(int value, int dpi)
        => (int)Math.Round(value * Math.Max(96, dpi) / 96D);

    internal static Size ScaleFrom96(Size value, int dpi)
        => new(ScaleFrom96(value.Width, dpi), ScaleFrom96(value.Height, dpi));

    public static Size ConstrainWindowSize(Size requested, Size workingArea, int dpi = 96)
    {
        var margin = ScaleFrom96(ScreenMargin, dpi);
        var maximumWidth = Math.Max(1, workingArea.Width - margin * 2);
        var maximumHeight = Math.Max(1, workingArea.Height - margin * 2);
        return new Size(
            Math.Min(requested.Width, maximumWidth),
            Math.Min(requested.Height, maximumHeight));
    }

    public static Action Enable(Form form, bool contentCanScroll = true)
    {
        form.AutoScaleMode = AutoScaleMode.Dpi;
        if (contentCanScroll) form.AutoScroll = true;
        var designSize = form.Size;
        var designMinimumSize = form.MinimumSize;
        var timer = new System.Windows.Forms.Timer { Interval = 200 };
        var applying = false;

        void FitToCurrentScreen()
        {
            if (form.IsDisposed || !form.IsHandleCreated) return;
            timer.Stop();
            if (form.WindowState != FormWindowState.Normal)
            {
                form.PerformLayout();
                return;
            }
            var dpi = Math.Max(96, form.DeviceDpi);
            var workingArea = Screen.FromControl(form).WorkingArea;
            var requested = ScaleFrom96(designSize, dpi);
            var fitted = ConstrainWindowSize(requested, workingArea.Size, dpi);
            var minimum = ScaleFrom96(designMinimumSize, dpi);
            applying = true;
            form.SuspendLayout();
            try
            {
                form.MinimumSize = new Size(
                    Math.Min(minimum.Width, fitted.Width),
                    Math.Min(minimum.Height, fitted.Height));
                if (form.Width != fitted.Width || form.Height != fitted.Height)
                    form.Size = fitted;

                var left = Math.Clamp(form.Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - form.Width));
                var top = Math.Clamp(form.Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - form.Height));
                form.Location = new Point(left, top);
            }
            finally
            {
                form.ResumeLayout(true);
                applying = false;
            }
        }

        void QueueFit()
        {
            if (form.IsDisposed || !form.IsHandleCreated) return;
            if (form.InvokeRequired)
            {
                try { form.BeginInvoke(QueueFit); }
                catch (InvalidOperationException) { }
                return;
            }
            timer.Stop();
            timer.Start();
        }

        void DisplayChanged(object? _, EventArgs __) => QueueFit();
        void PreferencesChanged(object? _, UserPreferenceChangedEventArgs __) => QueueFit();
        timer.Tick += (_, _) => FitToCurrentScreen();
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        SystemEvents.UserPreferenceChanged += PreferencesChanged;
        form.Shown += (_, _) => QueueFit();
        form.DpiChanged += (_, _) => QueueFit();
        form.VisibleChanged += (_, _) => { if (form.Visible) QueueFit(); };
        form.ResizeEnd += (_, _) =>
        {
            if (applying || form.WindowState != FormWindowState.Normal) return;
            var dpi = Math.Max(96, form.DeviceDpi);
            designSize = new Size(
                (int)Math.Round(form.Width * 96D / dpi),
                (int)Math.Round(form.Height * 96D / dpi));
        };
        form.Disposed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemEvents.UserPreferenceChanged -= PreferencesChanged;
            timer.Dispose();
        };
        return QueueFit;
    }
}

internal sealed class ThrottledProgress<T>(Action<T> handler, TimeSpan minimumInterval) : IProgress<T>
{
    private long _nextAllowedTick;
    private readonly long _intervalMilliseconds = Math.Max(1, (long)minimumInterval.TotalMilliseconds);

    public void Report(T value)
    {
        var now = Environment.TickCount64;
        while (true)
        {
            var next = Volatile.Read(ref _nextAllowedTick);
            if (now < next) return;
            if (Interlocked.CompareExchange(ref _nextAllowedTick, now + _intervalMilliseconds, next) != next) continue;
            handler(value);
            return;
        }
    }
}
