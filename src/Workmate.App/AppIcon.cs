namespace Workmate;

internal static class AppIcon
{
    public static Icon Create(int size)
    {
        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("Workmate.ico");
            if (stream is not null)
            {
                using var icon = new Icon(stream, new Size(size, size));
                return (Icon)icon.Clone();
            }
        }
        catch
        {
        }
        return (Icon)SystemIcons.Application.Clone();
    }
}
