namespace AISalon.App.ViewModels;

internal static class TimeFormatter
{
    public static string Format(DateTimeOffset value)
    {
        var local = value.ToLocalTime();
        var now = DateTimeOffset.Now;
        var elapsed = now - local;

        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "刚刚";
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return $"{(int)elapsed.TotalMinutes} 分钟前";
        }

        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm");
        }

        if (local.Date == now.Date.AddDays(-1))
        {
            return $"昨天 {local:HH:mm}";
        }

        return local.ToString("MM-dd HH:mm");
    }
}
