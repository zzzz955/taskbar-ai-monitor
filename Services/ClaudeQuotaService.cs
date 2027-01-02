using System.IO;
using System.Net.Http;
using System.Text.Json;
using TaskbarAiMonitor.Models;

namespace TaskbarAiMonitor.Services;

public class ClaudeQuotaService
{
    private readonly MonitorConfig _config;
    private readonly string _credentialsPath;
    private readonly string _claudeJsonPath;
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    private int _lastPercent = 0;
    private string _lastDetail = "Claude: 측정 대기 중...";

    public ClaudeQuotaService(MonitorConfig config)
    {
        _config = config;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _credentialsPath = Path.Combine(userProfile, ".claude", ".credentials.json");
        _claudeJsonPath = Path.Combine(userProfile, ".claude.json");
    }

    public bool IsSubscribed { get; private set; }

    // 플랜에 적용되는 한도 구간 (짧은 구간부터). five_hour가 null인 플랜은 주간만
    public IReadOnlyList<QuotaWindow> Windows { get; private set; } = [];

    private string _plan = "";

    // ~/.claude/.credentials.json 의 subscriptionType 이 유료 플랜인지 확인
    private bool ReadIsSubscribed()
    {
        try
        {
            if (!File.Exists(_credentialsPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(_credentialsPath));
            if (doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
                oauth.TryGetProperty("subscriptionType", out var st) &&
                st.ValueKind == JsonValueKind.String)
            {
                string type = st.GetString() ?? "";
                _plan = type.Length > 0 ? char.ToUpperInvariant(type[0]) + type[1..] : "";
                return type.Length > 0 && !type.Equals("free", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    public async Task<(int Percent, string Detail)> GetQuotaAsync()
    {
        IsSubscribed = ReadIsSubscribed();

        // 1. 실시간 Anthropic 공식 API 직접 호출 (중간 조기 리셋 및 실시간 쿼터 즉시 반영)
        try
        {
            if (File.Exists(_credentialsPath))
            {
                var credJson = await File.ReadAllTextAsync(_credentialsPath);
                using var credDoc = JsonDocument.Parse(credJson);
                if (credDoc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
                    oauth.TryGetProperty("accessToken", out var tokenElem))
                {
                    string? token = tokenElem.GetString();
                    if (!string.IsNullOrEmpty(token))
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
                        req.Headers.Add("Authorization", $"Bearer {token}");
                        req.Headers.Add("User-Agent", "claude-code/0.2.29");

                        using var resp = await _httpClient.SendAsync(req);
                        if (resp.IsSuccessStatusCode)
                        {
                            var respJson = await resp.Content.ReadAsStringAsync();
                            using var doc = JsonDocument.Parse(respJson);
                            var root = doc.RootElement;

                            var windows = ParseWindows(root);
                            if (windows.Count > 0) return Apply(windows, "실시간 API");
                        }
                    }
                }
            }
        }
        catch { }

        // 2. Fallback: 로컬 ~/.claude.json 파일 캐시 읽기
        return GetQuotaFromLocalFile();
    }

    private (int Percent, string Detail) Apply(List<QuotaWindow> windows, string source)
    {
        Windows = windows;
        _lastPercent = windows[^1].Remaining;
        _lastDetail = $"Claude Code ({_plan} 플랜 - {source})\n" + string.Join("\n", windows.Select(w => w.Describe()));
        return (_lastPercent, _lastDetail);
    }

    public static List<QuotaWindow> ParseWindows(JsonElement root)
    {
        var windows = new List<QuotaWindow>();
        foreach (var (name, length) in new[] { ("five_hour", QuotaWindow.FiveHours), ("seven_day", QuotaWindow.Week) })
        {
            if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) continue;

            double used = w.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : 0;
            // 5시간 세션이 시작되지 않았으면 resets_at이 null
            DateTime? resetsAt = w.TryGetProperty("resets_at", out var r) && DateTimeOffset.TryParse(r.GetString(), out var dt)
                ? dt.UtcDateTime
                : null;
            windows.Add(new QuotaWindow(length, (int)Math.Round(used), resetsAt));
        }
        return windows;
    }

    private (int Percent, string Detail) GetQuotaFromLocalFile()
    {
        try
        {
            if (File.Exists(_claudeJsonPath))
            {
                var json = File.ReadAllText(_claudeJsonPath);
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("cachedUsageUtilization", out var cached) &&
                    cached.TryGetProperty("utilization", out var util))
                {
                    // 초기화 시점이 지난 구간은 캐시 값 대신 100% 잔여로 본다
                    var windows = ParseWindows(util)
                        .Select(w => w.ResetsAtUtc <= DateTime.UtcNow ? w with { UsedPercent = 0, ResetsAtUtc = null } : w)
                        .ToList();
                    if (windows.Count > 0) return Apply(windows, "로컬 캐시");
                }
            }
        }
        catch { }

        return (_lastPercent, _lastDetail);
    }
}
