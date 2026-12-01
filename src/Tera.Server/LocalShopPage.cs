// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

/// <summary>
/// Loads the self-contained, ES5/Awesomium-compatible HTML UI for the local TERA Shop (/shop)
/// from the embedded <c>Resources/shop.html</c> asset.
/// </summary>
internal static class LocalShopPage
{
    private const string ResourceName = "Tera.Server.Resources.shop.html";

    public static readonly byte[] HtmlBytes = LoadHtmlBytes();

    private static byte[] LoadHtmlBytes()
    {
        using var stream = typeof(LocalShopPage).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{ResourceName}'.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
