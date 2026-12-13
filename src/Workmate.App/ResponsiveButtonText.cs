namespace Workmate;

internal static class ResponsiveButtonText
{
    public static void Enable(Button button, float minimumFontSize = 8.5F)
    {
        var family = button.Font.FontFamily;
        var maximumFontSize = button.Font.Size;
        var style = button.Font.Style;
        Font? fittedFont = null;

        void Fit()
        {
            if (button.IsDisposed || button.ClientSize.Width <= 0 || button.ClientSize.Height <= 0) return;
            var available = new Size(Math.Max(1, button.ClientSize.Width - 18), Math.Max(1, button.ClientSize.Height - 12));
            var chosen = maximumFontSize;
            Size Measure(Font font)
            {
                var single = TextRenderer.MeasureText(button.Text, font, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                if (single.Width <= available.Width) return single;
                return TextRenderer.MeasureText(button.Text, font,
                    new Size(available.Width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            }
            using (var probe = new Font(family, chosen, style, GraphicsUnit.Point))
            {
                var measured = Measure(probe);
                if (measured.Width > available.Width || measured.Height > available.Height)
                {
                    var low = minimumFontSize;
                    var high = maximumFontSize;
                    for (var i = 0; i < 8; i++)
                    {
                        var middle = (low + high) / 2F;
                        using var candidate = new Font(family, middle, style, GraphicsUnit.Point);
                        measured = Measure(candidate);
                        if (measured.Width <= available.Width && measured.Height <= available.Height) low = middle;
                        else high = middle;
                    }
                    chosen = low;
                }
            }

            if (fittedFont is not null && Math.Abs(fittedFont.Size - chosen) < 0.1F) return;
            var replacement = new Font(family, chosen, style, GraphicsUnit.Point);
            var previous = fittedFont;
            fittedFont = replacement;
            button.Font = replacement;
            previous?.Dispose();
        }

        button.SizeChanged += (_, _) => Fit();
        button.TextChanged += (_, _) => Fit();
        button.HandleCreated += (_, _) => button.BeginInvoke(Fit);
        button.Disposed += (_, _) => fittedFont?.Dispose();
        Fit();
    }
}
