using Shared.Models.Events;
using Shared.Services;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Phantom;

public static class Service
{
    async public static Task ProxyApiCreateHttpRequest(EventProxyApiCreateHttpRequest e)
    {
        if (e.plugin != null && e.plugin.Equals("phantom", StringComparison.OrdinalIgnoreCase))
        {
            var reference = e.decryptLink?.userdata as PhantomStreamRef;
            var watch = reference == null ? null : PhantomSessions.Get(reference.id);
            var ct = e.request?.HttpContext?.RequestAborted ?? CancellationToken.None;
            if (watch?.CanRefresh != true || !await watch.EnsureReadyAsync(ct).ConfigureAwait(false))
            {
                if (ModInit.conf?.debug == true)
                    Console.WriteLine("[Phantom] live WS edge_hash unavailable");

                e.requestMessage.RequestUri = null;
                return;
            }

            if (!string.IsNullOrEmpty(reference.resolution))
                watch.resolution = reference.resolution;

            bool isPlaylist = e.uri?.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true;
            string acceptsControls = isPlaylist ? watch.PlaylistToken() : watch.edge_hash;
            if (string.IsNullOrWhiteSpace(acceptsControls))
            {
                e.requestMessage.RequestUri = null;
                return;
            }

            if (!isPlaylist)
                watch.UpdatePosition(e.uri?.AbsolutePath);

            var range = e.requestMessage.Headers.TryGetValues("Range", out var ranges) ? ranges.ToArray() : null;
            var ifRange = e.requestMessage.Headers.TryGetValues("If-Range", out var ifRanges) ? ifRanges.ToArray() : null;
            e.requestMessage.Headers.Clear();

            e.requestMessage.Headers.TryAddWithoutValidation("Connection", "keep-alive");
            e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua", Http.defaultUaHeaders["sec-ch-ua"]);
            e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            e.requestMessage.Headers.TryAddWithoutValidation("User-Agent", Http.UserAgent);
            e.requestMessage.Headers.TryAddWithoutValidation("Accept", "*/*");
            e.requestMessage.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,uk-UA;q=0.8,uk;q=0.7,en-US;q=0.6,en;q=0.5");
            e.requestMessage.Headers.TryAddWithoutValidation("Accepts-Controls", acceptsControls);
            e.requestMessage.Headers.TryAddWithoutValidation("Authorizations", "Bearer pXzvbyDGLYyB6VkwsWZDv3iMKZtsXNzpzRyxZUcsKHXxsSeaYakbo3hw9mBFRc5VQTpqAX6BW8aDEqyLaHYcXSQiV6KHYTVTK6MYRphNAy5sBjtrevqkDzKmLqNdfMZGEU9NELjmtKfZy3RNGzCd767sNh1mXEj4tCcvqndHtzmwAbZNkhm4ghDEasodotMBewypNQ56uotJAQGX11csfeRfBAPk8DcUWWkkqzxca8vbnEw12vUFbBzT6hz8ZB3F3dzUhUXoL2cr1WM1bXQArRCS1MUNMz3X5WDMMQoZKxj2AMTRqp7QQX4dDB9B7VzEZTmyFULhm1AcHHMkoMvSVvKYoBoAKLycYAgMHeD4ECJcGEAGpnkJhrV57zQ7");
            e.requestMessage.Headers.TryAddWithoutValidation("Origin", watch.requestOrigin);
            e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            e.requestMessage.Headers.TryAddWithoutValidation("Referer", watch.requestReferer);
            e.requestMessage.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br, zstd");

            if (range != null)
                e.requestMessage.Headers.TryAddWithoutValidation("Range", range);
            if (ifRange != null)
                e.requestMessage.Headers.TryAddWithoutValidation("If-Range", ifRange);

            if (e.requestMessage.Content?.Headers != null)
                e.requestMessage.Content.Headers.Clear();
        }
    }
}
