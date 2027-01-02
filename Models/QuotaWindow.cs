namespace TaskbarAiMonitor.Models;

// 사용량 한도 구간 하나 (5시간 / 주간). 플랜에 따라 존재하는 구간만 만들어진다.
public record QuotaWindow(TimeSpan Length, int UsedPercent, DateTime? ResetsAtUtc)
{
    public static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public int Remaining => Math.Clamp(100 - UsedPercent, 0, 100);

    // 위젯에 표시하는 짧은 이름 (5h, 7d)
    public string ShortLabel => Length.TotalDays >= 1
        ? $"{Math.Round(Length.TotalDays)}d"
        : $"{Math.Round(Length.TotalHours)}h";

    private string LongLabel => Length.TotalDays switch
    {
        >= 6.5 and < 7.5 => "주간",
        >= 1 => $"{Math.Round(Length.TotalDays)}일",
        _ => $"{Math.Round(Length.TotalHours)}시간"
    };

    public string Describe() =>
        $"{LongLabel} 잔여량: {Remaining}% (사용률: {UsedPercent}%)\n" +
        $"{LongLabel} 초기화 예정: {FormatReset()}";

    private string FormatReset()
    {
        if (ResetsAtUtc is not { } utc) return "N/A";

        var local = utc.ToLocalTime();
        var diff = utc - DateTime.UtcNow;
        string diffText = diff.TotalDays >= 1
            ? $"{(int)diff.TotalDays}일 {diff.Hours}시간 뒤"
            : $"{Math.Max(0, (int)diff.TotalHours)}시간 {Math.Max(0, diff.Minutes)}분 뒤";
        string datePart = local.Date == DateTime.Today ? "오늘" : $"{local:M월 d일}";
        return $"{datePart} {local:HH:mm} ({diffText})";
    }
}
