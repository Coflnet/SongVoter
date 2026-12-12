using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.SongVoter.DBModels;
using Coflnet.SongVoter.Middleware;
using Coflnet.SongVoter.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Coflnet.SongVoter.Controllers;

[ApiController, Authorize, Route("api/party/playlist/youtube"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PartyPlaylistController(SVContext db, IDService ids, MusicImport music, PartyService parties) : ControllerBase
{
    private const int PlaylistLimit = 30;
    private record PlaylistItem(string Id, string Video);
    private record PlaylistStatus(bool Available, bool Connected, string PlaylistId);

    private bool Available(Party party) => party.SupportedPlatforms.HasFlag(Platforms.Youtube) && music.Configured("youtube");
    private PlaylistStatus Status(Party party, Oauth2Token token = null) => new(Available(party), MusicImport.CanWritePlaylist(token),
        token?.AuthCode == null ? null : music.Unprotect(token.AuthCode));

    private async Task<Party> OwnedParty(int userId) =>
        await db.Parties.AsNoTracking().FirstOrDefaultAsync(p => p.Creator.Id == userId) ??
        throw new ApiException(HttpStatusCode.Forbidden, "Only the party host can manage its saved playlist.");

    private IQueryable<Oauth2Token> Connection(Party party, int userId) =>
        db.Set<Oauth2Token>().Where(t => t.User.Id == userId && t.ExternalId == MusicImport.PlaylistMarker(party.Id));

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var userId = ids.UserId(this);
        var party = await OwnedParty(userId);
        return Ok(Status(party, await Connection(party, userId).AsNoTracking().SingleOrDefaultAsync()));
    }

    [HttpDelete]
    public async Task<IActionResult> Disconnect()
    {
        var userId = ids.UserId(this);
        var party = await OwnedParty(userId);
        await MusicImport.DisconnectPlaylist(db, userId, party.Id);
        return Ok(Status(party));
    }

    [HttpPost("sync")]
    public async Task<IActionResult> Sync()
    {
        var userId = ids.UserId(this);
        var party = await OwnedParty(userId);
        if (!Available(party)) return Ok(Status(party, await Connection(party, userId).AsNoTracking().SingleOrDefaultAsync()));
        using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        // Keep overlapping syncs and unlink requests from changing the same connection at once.
        var token = await MusicImport.LockPlaylist(db, userId, MusicImport.PlaylistMarker(party.Id));
        if (!MusicImport.CanWritePlaylist(token)) return Ok(Status(party));
        party = await db.Parties.AsNoTracking().Include(p => p.Creator).Include(p => p.Members)
            .SingleOrDefaultAsync(p => p.Id == party.Id && p.Creator.Id == userId);
        if (party == null) return Forbid();
        var songs = await parties.Songs(party);
        var current = YoutubeId(songs.FirstOrDefault(s => s.SongId == party.CurrentSongId));
        var queue = PartyService.Ranked(party, songs)
            .Where(s => s.SongId != party.CurrentSongId && PartyService.Score(s, party, songs) > 0)
            .Select(YoutubeId).Prepend(current).Where(id => id != null).Distinct().Take(PlaylistLimit).ToArray();
        try {
            var access = await music.PlaylistAccess(token);
            var id = Status(party, token).PlaylistId;
            if (id == null) {
                var created = await music.YoutubePlaylistRequest(HttpMethod.Post, "playlists?part=snippet,status", access,
                    new { snippet = new { title = party.Name + " · SongVoter", description = "This private playlist follows your SongVoter party queue." },
                        status = new { privacyStatus = "private" } });
                id = created.GetProperty("id").GetString();
                token.AuthCode = music.Protect(id);
                await db.SaveChangesAsync();
            } else {
                var result = await music.YoutubePlaylistRequest(HttpMethod.Get, "playlists?part=status&id=" + Uri.EscapeDataString(id), access);
                var playlist = result.GetProperty("items").EnumerateArray().FirstOrDefault();
                if (playlist.ValueKind != System.Text.Json.JsonValueKind.Object || playlist.GetProperty("status").GetProperty("privacyStatus").GetString() != "private")
                    throw new ApiException(HttpStatusCode.BadRequest, "Keep this playlist private in YouTube, or unlink it and connect a new playlist.");
            }
            await Reconcile(id, access, queue, current);
        } catch (ApiException error) when (error.StatusCode == HttpStatusCode.Conflict) {
            db.Remove(token);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(Status(party));
        } catch (ApiException) {
            // Keep the playlist ID if YouTube accepted creation before rejecting a later request.
            await transaction.CommitAsync();
            throw;
        }
        await transaction.CommitAsync();
        return Ok(Status(party, token));
    }

    private static string YoutubeId(PartySong song) => song?.Song.ExternalSongs
        .FirstOrDefault(s => s.Platform == Platforms.Youtube && Regex.IsMatch(s.ExternalId ?? "", "^[A-Za-z0-9_-]{11}$"))?.ExternalId;

    private async Task Reconcile(string playlistId, string access, string[] queue, string current)
    {
        var result = await music.YoutubePlaylistRequest(HttpMethod.Get,
            "playlistItems?part=snippet&maxResults=50&playlistId=" + Uri.EscapeDataString(playlistId), access);
        if (result.TryGetProperty("nextPageToken", out _))
            throw new ApiException(HttpStatusCode.BadRequest, "Keep the SongVoter playlist at 50 songs or fewer to sync it.");
        var items = result.GetProperty("items").EnumerateArray().Select(i => (Id: i.GetProperty("id").GetString(), Snippet: i.GetProperty("snippet")))
            .OrderBy(i => i.Snippet.GetProperty("position").GetInt32())
            .Select(i => new PlaylistItem(i.Id, i.Snippet.GetProperty("resourceId").GetProperty("videoId").GetString())).ToList();
        var seen = new HashSet<string>();
        foreach (var item in items.ToArray()) {
            if (queue.Contains(item.Video) && seen.Add(item.Video)) continue;
            await music.YoutubePlaylistRequest(HttpMethod.Delete, "playlistItems?id=" + Uri.EscapeDataString(item.Id), access);
            items.Remove(item);
        }

        // Keep the longest already ordered subsequence. If the current video is present, preserve
        // its item in place and move any videos preceding it instead.
        var anchor = items.FindIndex(i => i.Video == current);
        var best = new List<string>();
        var paths = new List<List<string>>();
        foreach (var item in items.Skip(anchor + 1)) {
            var rank = Array.IndexOf(queue, item.Video);
            var path = paths.Where(p => Array.IndexOf(queue, p[^1]) < rank).OrderByDescending(p => p.Count).FirstOrDefault();
            var extended = path == null ? new List<string> { item.Video } : [.. path, item.Video];
            paths.Add(extended);
            if (extended.Count > best.Count) best = extended;
        }

        for (var index = queue.Length - 1; index >= 0; index--) {
            var video = queue[index];
            var oldPosition = items.FindIndex(i => i.Video == video);
            if (best.Contains(video) || video == current && oldPosition >= 0) continue;
            var existing = oldPosition >= 0 ? items[oldPosition] : null;
            if (existing != null) items.RemoveAt(oldPosition);
            var position = index + 1 == queue.Length ? items.Count : items.FindIndex(i => i.Video == queue[index + 1]);
            var snippet = new { playlistId, position, resourceId = new { kind = "youtube#video", videoId = video } };
            if (existing == null) {
                var inserted = await music.YoutubePlaylistRequest(HttpMethod.Post, "playlistItems?part=snippet", access, new { snippet });
                existing = new PlaylistItem(inserted.GetProperty("id").GetString(), video);
            } else if (oldPosition != position) {
                await music.YoutubePlaylistRequest(HttpMethod.Put, "playlistItems?part=snippet", access, new { id = existing.Id, snippet });
            }
            items.Insert(position, existing);
        }
    }
}
