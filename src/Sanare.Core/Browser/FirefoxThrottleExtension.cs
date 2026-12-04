using System.Globalization;

namespace Sanare.Core.Browser;

/// <summary>
/// The WebExtension that makes Firefox ask <see cref="NavigationGateServer"/> before every document request, using
/// blocking <c>webRequest</c> listeners (Firefox has no CDP <c>Fetch</c> equivalent). It fails open: when the server is
/// unreachable the navigation proceeds. It also acknowledges a navigation to the gate's <c>handshake</c> address, so a client that
/// launches its own Firefox can wait until the extension is actually throttling.
/// </summary>
internal static class FirefoxThrottleExtension
{
    public const string Id = "sanare-throttle@sanare.invalid";

    private const string Manifest = """
        {
          "manifest_version": 2,
          "name": "Sanare rate limit",
          "version": "1.0",
          "browser_specific_settings": { "gecko": { "id": "sanare-throttle@sanare.invalid" } },
          "permissions": ["webRequest", "webRequestBlocking", "http://*/*", "https://*/*"],
          "background": { "scripts": ["background.js"] }
        }
        """;

    private const string Background = """
        const base = "__BASE__";
        const filter = { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "sub_frame"] };
        const own = (details) => details.url.startsWith(base);

        browser.webRequest.onBeforeRequest.addListener(async (details) => {
          if (own(details)) {
            const nonce = new URL(details.url).searchParams.get("handshake");
            if (nonce) fetch(`${base}/ack?nonce=${encodeURIComponent(nonce)}`).catch(() => {});
            return {};
          }
          try {
            const reply = await fetch(`${base}/admit?url=${encodeURIComponent(details.url)}`);
            const { retryAfter } = await reply.json();
            return retryAfter === null
              ? {}
              : { redirectUrl: `${base}/limited?url=${encodeURIComponent(details.url)}&retry=${retryAfter}` };
          } catch {
            return {};
          }
        }, filter, ["blocking"]);

        browser.webRequest.onHeadersReceived.addListener(async (details) => {
          if (own(details)) return {};
          const retryAfter = (details.responseHeaders ?? []).find((h) => h.name.toLowerCase() === "retry-after")?.value ?? "";
          try {
            await fetch(`${base}/response?url=${encodeURIComponent(details.url)}&status=${details.statusCode}&retryAfter=${encodeURIComponent(retryAfter)}`, { method: "POST" });
          } catch {
          }
          return {};
        }, filter, ["blocking", "responseHeaders"]);
        """;

    /// <summary>Writes the extension to <paramref name="directory"/>, wired to <paramref name="gate"/>.</summary>
    public static void Write(string directory, Uri gate)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.json"), Manifest);
        File.WriteAllText(Path.Combine(directory, "background.js"), Background.Replace("__BASE__", gate.ToString().TrimEnd('/'), StringComparison.Ordinal));
    }
}
