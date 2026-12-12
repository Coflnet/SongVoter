using System.Linq;
using Coflnet.SongVoter.DBModels;
using Microsoft.Extensions.Configuration;

namespace Coflnet.SongVoter.Service;

public class MusicPlatforms(IConfiguration configuration)
{
    public bool SpotifyEnabled { get; } = configuration.GetValue<bool>("spotify:enabled");
    public Platforms Available(Platforms platforms) => SpotifyEnabled ? platforms : platforms & ~Platforms.Spotify;
    public bool Allows(Song song) => SpotifyEnabled || song.ExternalSongs.Any(e => e.Platform == Platforms.Youtube);
}
