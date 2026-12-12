using Coflnet.SongVoter.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Coflnet.SongVoter.Controllers;

[ApiController, Route("api/config")]
public class ConfigController(IConfiguration configuration, MusicPlatforms platforms) : ControllerBase
{
    [HttpGet, AllowAnonymous]
    public object Get() => platforms.SpotifyEnabled
        ? new { spotifyClientId = configuration["spotify:clientid"], paidPriorityEnabled = false }
        : new { paidPriorityEnabled = false };
}
