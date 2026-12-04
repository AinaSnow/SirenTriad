using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace SirenTriad.Core;

public sealed class SolverClient : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    public async Task<MoveResponse> Solve(string baseUrl, MoveRequest request, CancellationToken token)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/ai_move", UriKind.Absolute, out var uri)
            || uri.Scheme != "http" || !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("请使用本机 HTTP 服务地址，例如 http://127.0.0.1:5000。");
        using var response = await http.PostAsJsonAsync(uri, request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            throw new HttpRequestException($"求解器返回 HTTP {(int)response.StatusCode}：{ReadError(body)}");
        }
        return await response.Content.ReadFromJsonAsync<MoveResponse>(token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("求解器返回空响应。");
    }

    internal static string ReadError(string body)
    {
        // Flask often escapes Unicode. Keep a readable error in the UI and diagnostic export.
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                body = error.GetString() ?? body;
        }
        catch (JsonException) { }
        return body[..Math.Min(1000, body.Length)];
    }

    public void Dispose() => http.Dispose();
}
