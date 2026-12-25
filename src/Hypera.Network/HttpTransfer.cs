using System.Net.Http.Headers;
using System.Text;
using Hypera.Plugins;

namespace Hypera.Network;

internal static class HttpTransfer
{
    public static async Task RunAsync(
        HttpMessageInvoker invoker, string userAgent, PluginExchange exchange, Func<string, string?> secretOf, CancellationToken cancellationToken)
    {
        while (true)
        {
            using HttpRequestMessage request = Request(userAgent, exchange, secretOf);
            using HttpResponseMessage response = await invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            string? location = response.Headers.NonValidated.TryGetValues("Location", out HeaderStringValues found)
                ? found.FirstOrDefault()
                : null;
            if (exchange.TryRedirect(status, location))
            {
                continue;
            }

            exchange.Started(status, Pairs(response.Headers).Concat(Pairs(response.Content.Headers)));
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                var buffer = new byte[8 * 1024];
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    exchange.Receive(buffer.AsSpan(0, read));
                }
            }

            return;
        }
    }

    private static HttpRequestMessage Request(string userAgent, PluginExchange exchange, Func<string, string?> secretOf)
    {
        var request = new HttpRequestMessage(new HttpMethod(exchange.Method), exchange.Address);
        if (exchange.Body is { } body)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", exchange.ContentType);
        }

        foreach ((string name, string value) in exchange.GetHeaders(secretOf))
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                (request.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(name, value);
            }
        }

        if (!request.Headers.NonValidated.Contains("User-Agent"))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        return request;
    }

    private static IEnumerable<KeyValuePair<string, string>> Pairs(HttpHeaders headers) =>
        from header in headers.NonValidated
        from value in header.Value
        select KeyValuePair.Create(header.Key, value);
}
