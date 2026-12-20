using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Drtv;

[ApiController]
[Authorize]
public class DrtvSearchController : ControllerBase
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    [HttpGet("Drtv/Search")]
    public async Task<ActionResult> Search([FromQuery] string term, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 2)
        {
            return BadRequest("Enter at least two characters.");
        }

        var url = "https://api.drtv-platform.dr.dk/api/v2/search?term=" + Uri.EscapeDataString(term.Trim())
            + "&sessionId=" + Guid.NewGuid()
            + "&group=0&device=web_browser&lang=da&max_results=20&sub=Anonymous"
            + "&ff=idp,ldp,rpt&segments=drtv,optedout";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return Content(body, "application/json");
    }
}
