using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace HomeLlm.Core.Engine;

public sealed class LlamaException(int status, string body) : Exception($"Engine returned HTTP {status}: {body}")
{
    public int Status => status;
    public string Body => body;
}

public sealed class LlamaClient(HttpClient http, Uri baseUri, string key)
{
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool stream = false)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        var option = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        var response = await http.SendAsync(request, option, ct);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }
        using (response)
        {
            throw new LlamaException((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
    }

    public async Task<JsonNode?> JsonAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, body, ct);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }
}
