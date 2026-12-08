using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TaskbarAiMonitor.Models;

namespace TaskbarAiMonitor.Services;

public class CopilotQuotaService
{
    private readonly MonitorConfig _config;
    private readonly string _copilotDir;
    private readonly string _configPath;
    private readonly string _historyPath;
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    // GitHub 플랜 API에서 유료 Copilot 플랜이 확인된 경우에만 true
    public bool IsSubscribed { get; private set; }

    public CopilotQuotaService(MonitorConfig config)
    {
        _config = config;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _copilotDir = Path.Combine(userProfile, ".copilot");
        _configPath = Path.Combine(_copilotDir, "config.json");
        _historyPath = Path.Combine(_copilotDir, "command-history-state.json");
    }

    public async Task<(int Percent, string Detail)> GetQuotaAsync()
    {
        try
        {
            string? loginUser = null;
            if (File.Exists(_configPath))
            {
                try
                {
                    // config.json 은 "//" 주석으로 시작하므로 주석 허용 필요
                    using var doc = JsonDocument.Parse(File.ReadAllText(_configPath),
                        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    if (doc.RootElement.TryGetProperty("lastLoggedInUser", out var u) &&
                        u.TryGetProperty("login", out var logElem))
                    {
                        loginUser = logElem.GetString();
                    }
                }
                catch { }
            }

            int historyCount = 0;
            if (File.Exists(_historyPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_historyPath));
                    if (doc.RootElement.TryGetProperty("commandHistory", out var hist) &&
                        hist.ValueKind == JsonValueKind.Array)
                    {
                        historyCount = hist.GetArrayLength();
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(loginUser))
            {
                string? plan = await FetchPlanAsync(loginUser);
                // 미구독: "no_access", 무료: "free_limited_copilot"
                IsSubscribed = !string.IsNullOrEmpty(plan) &&
                               plan != "no_access" &&
                               !plan.Contains("free", StringComparison.OrdinalIgnoreCase);

                int percent = 100;
                string detail = $"GitHub Copilot CLI\n" +
                               $"계정: @{loginUser} (GitHub)\n" +
                               $"플랜: {plan ?? "확인 불가"}\n" +
                               $"명령 기록: {historyCount}회\n" +
                               $"상태: 로그인됨 (정상)";
                return (percent, detail);
            }
            else
            {
                IsSubscribed = false;
                int percent = 0;
                string detail = $"GitHub Copilot CLI\n" +
                               $"로그인 정보 없음 (copilot login 필요)";
                return (percent, detail);
            }
        }
        catch (Exception ex)
        {
            IsSubscribed = false;
            return (0, $"Copilot: 측정 오류 ({ex.Message})");
        }
    }

    // Copilot CLI가 Windows 자격 증명 관리자에 저장한 토큰으로 계정의 Copilot 플랜 조회
    private static async Task<string?> FetchPlanAsync(string loginUser)
    {
        try
        {
            string? token = ReadCredential($"copilot-cli/https://github.com:{loginUser}");
            if (string.IsNullOrEmpty(token)) return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/copilot_internal/user");
            req.Headers.Add("Authorization", $"Bearer {token}");
            req.Headers.Add("User-Agent", "TaskbarAiMonitor");
            req.Headers.Add("Accept", "application/json");

            using var resp = await _httpClient.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            // copilot_plan 은 미구독 계정도 "individual" 로 내려오므로 access_type_sku 로 판별
            return doc.RootElement.TryGetProperty("access_type_sku", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadCredential(string target)
    {
        if (!CredRead(target, 1 /* CRED_TYPE_GENERIC */, 0, out var ptr)) return null;
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return null;

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    // CREDENTIALW 의 앞부분 (CredentialBlob 까지만 사용)
    [StructLayout(LayoutKind.Sequential)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
