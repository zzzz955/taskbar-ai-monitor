using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using TaskbarAiMonitor.Models;

namespace TaskbarAiMonitor.Services;

public class CodexQuotaService
{
    private readonly MonitorConfig _config;
    private readonly string _authPath;
    private readonly string _cookiePath;
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    private int _lastPercent = 0;
    private string _lastDetail = "Codex: 측정 대기 중...";
    private bool _hasSuccessData = false;

    // 사용량 API 응답의 plan_type 기준. 응답을 받지 못하면 마지막 확인값 유지
    public bool IsSubscribed { get; private set; }

    // 플랜에 적용되는 한도 구간 (짧은 구간부터). Pro는 주간만, Plus는 5시간 + 주간
    public IReadOnlyList<QuotaWindow> Windows { get; private set; } = [];

    public CodexQuotaService(MonitorConfig config)
    {
        _config = config;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _authPath = Path.Combine(userProfile, ".codex", "auth.json");
        _cookiePath = Path.Combine(userProfile, ".codex", "curl_cookies.txt");
    }

    public async Task<(int Percent, string Detail)> GetQuotaAsync()
    {
        try
        {
            if (!File.Exists(_authPath))
            {
                if (!_hasSuccessData) _lastDetail = "Codex: auth.json 없음";
                return (_lastPercent, _lastDetail);
            }

            var authText = await File.ReadAllTextAsync(_authPath);
            using var authDoc = JsonDocument.Parse(authText);

            if (!authDoc.RootElement.TryGetProperty("tokens", out var tokens) ||
                !tokens.TryGetProperty("access_token", out var tokenElem))
            {
                if (!_hasSuccessData) _lastDetail = "Codex: 토큰 파싱 실패";
                return (_lastPercent, _lastDetail);
            }

            string? token = tokenElem.GetString();
            if (string.IsNullOrEmpty(token))
            {
                if (!_hasSuccessData) _lastDetail = "Codex: 토큰 없음";
                return (_lastPercent, _lastDetail);
            }

            // Cloudflare WAF 세션 쿠키(__cf_bm)를 유지하면서 curl.exe로 호출
            var (json, curlErr) = await FetchViaCurlAsync(token);
            if (string.IsNullOrEmpty(json))
            {
                json = await FetchViaHttpClientAsync(token);
            }

            if (string.IsNullOrEmpty(json))
            {
                if (!_hasSuccessData)
                {
                    _lastDetail = $"Codex: 사용량 API 응답 없음 ({curlErr})";
                }
                return (_lastPercent, _lastDetail);
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string rawPlan = root.TryGetProperty("plan_type", out var p) ? p.GetString() ?? "Pro" : "Pro";
            IsSubscribed = !rawPlan.Equals("free", StringComparison.OrdinalIgnoreCase);
            string plan = rawPlan.ToLower() switch
            {
                "prolite" => "Pro Lite",
                "pro" => "Pro",
                "plus" => "Plus",
                _ => rawPlan
            };

            var windows = ParseWindows(root);
            if (windows.Count > 0)
            {
                string credits = "";
                if (root.TryGetProperty("credits", out var cr) &&
                    cr.TryGetProperty("balance", out var bal))
                {
                    credits = $"\n크레딧 잔액: {bal.GetString()}";
                }

                Windows = windows;
                _lastPercent = windows[^1].Remaining;
                _lastDetail = $"Codex ({plan})\n" + string.Join("\n", windows.Select(w => w.Describe())) + credits;
                _hasSuccessData = true;

                return (_lastPercent, _lastDetail);
            }
        }
        catch (Exception ex)
        {
            if (!_hasSuccessData) _lastDetail = $"Codex 조회 오류: {ex.Message}";
        }

        return (_lastPercent, _lastDetail);
    }

    // primary/secondary 중 어느 쪽이 주간인지는 플랜마다 다르므로 구간 길이로 구분한다
    public static List<QuotaWindow> ParseWindows(JsonElement root)
    {
        var windows = new List<QuotaWindow>();
        if (!root.TryGetProperty("rate_limit", out var rateLimit) || rateLimit.ValueKind != JsonValueKind.Object) return windows;

        foreach (var name in new[] { "primary_window", "secondary_window" })
        {
            if (!rateLimit.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) continue;

            DateTime? resetsAt = w.TryGetProperty("reset_at", out var r) && r.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeSeconds(r.GetInt64()).UtcDateTime
                : null;
            windows.Add(new QuotaWindow(
                TimeSpan.FromSeconds(w.GetProperty("limit_window_seconds").GetInt64()),
                (int)Math.Round(w.GetProperty("used_percent").GetDouble()),
                resetsAt));
        }
        return windows.OrderBy(w => w.Length).ToList();
    }

    private async Task<(string? Json, string? Error)> FetchViaCurlAsync(string token)
    {
        try
        {
            var curlPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
            if (!File.Exists(curlPath))
            {
                curlPath = "curl.exe";
            }

            var psi = new ProcessStartInfo
            {
                FileName = curlPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Cloudflare Bot Management(__cf_bm) 쿠키를 파일로 저장하고 매 요청 재사용
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("6");
            psi.ArgumentList.Add("-b");
            psi.ArgumentList.Add(_cookiePath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(_cookiePath);
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add($"Authorization: Bearer {token}");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add("User-Agent: codex-tui/0.154.0");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add("Accept: application/json");
            psi.ArgumentList.Add("https://chatgpt.com/backend-api/codex/usage");

            using var proc = Process.Start(psi);
            if (proc == null) return (null, "curl 실행 불가");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            string output = await stdoutTask;
            string err = await stderrTask;

            string trimmed = output.TrimStart();
            if (trimmed.StartsWith('{'))
            {
                return (output, null);
            }

            if (trimmed.StartsWith('<'))
            {
                return (null, "Cloudflare WAF 응답");
            }

            return (null, string.IsNullOrWhiteSpace(err) ? "JSON 아님" : err);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static async Task<string?> FetchViaHttpClientAsync(string token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/codex/usage");
            req.Headers.Add("Authorization", $"Bearer {token}");
            req.Headers.Add("User-Agent", "codex-tui/0.154.0");

            using var resp = await _httpClient.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                return await resp.Content.ReadAsStringAsync();
            }
        }
        catch { }

        return null;
    }
}
