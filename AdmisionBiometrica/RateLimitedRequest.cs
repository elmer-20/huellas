using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AdmisionBiometrica;

public static class RateLimitedRequest
{
    /// <summary>Un 429 rechaza la petición antes de guardarla: conserva el cuerpo y espera Retry-After.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url,
        HttpContent? content = null, CancellationToken cancellation = default, string? importToken = null)
    {
        var bytes = content == null ? null : await content.ReadAsByteArrayAsync(cancellation);
        for (int retry = 0; ; retry++)
        {
            cancellation.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, url);
            if (!string.IsNullOrWhiteSpace(importToken))
            {
                request.Headers.Add("X-Biometric-Import", "1");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", importToken);
            }
            if (bytes != null)
            {
                request.Content = new ByteArrayContent(bytes);
                foreach (var header in content!.Headers) request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            var response = await client.SendAsync(request, cancellation);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || retry >= 5) return response;
            var wait = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(60));
            response.Dispose();
            await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, cancellation);
        }
    }
}
