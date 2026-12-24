using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Drtv;

[ApiController]
public class DrtvSubtitleController : ControllerBase
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    [AllowAnonymous]
    [HttpGet("Drtv/Subtitle")]
    public async Task<ActionResult> Subtitle([FromQuery] string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host.EndsWith(".akamaized.net", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".dr-massive.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("dr.dk", StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest();
        }

        using var response = await Http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return NotFound();
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return File(bytes, "text/vtt; charset=utf-8");
    }
}
