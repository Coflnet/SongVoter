using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Coflnet.SongVoter.DBModels;
using Coflnet.SongVoter.Service;
using Coflnet.SongVoter.Migrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static SongVoter.Tests.EndToEndTests;

namespace SongVoter.Tests;

public class PartyPlaylistTests
{
    private const string Base = "/api/party/playlist/youtube";
    private const string Playlist = "PL-SongVoter-Test";
    private const string HostVideo = "dQw4w9WgXcQ";
    private const string GuestVideo = "aqz-KE-bpKQ";
    private const string ExtraVideo = "dX3k_QDnzHE";

    private sealed class Youtube : HttpMessageHandler
    {
        public List<(string Id, string Video)> Items { get; } = [];
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        public int Creations { get; private set; }
        public bool Private { get; set; } = true;
        private int nextId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath == "/token") {
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                var write = form["code"] == "write";
                return JsonResponse(new { access_token = write ? "write-token" : "read-token", refresh_token = "refresh-token", expires_in = 3600,
                    scope = write ? MusicImport.PlaylistScope : "https://www.googleapis.com/auth/youtube.readonly" });
            }
            Assert.Equal("www.googleapis.com", uri.Host);
            if (uri.AbsolutePath.EndsWith("/playlists") && query.TryGetValue("mine", out var mine) && mine == "true") {
                Assert.Equal("read-token", request.Headers.Authorization?.Parameter);
                return JsonResponse(new { items = Array.Empty<object>() });
            }
            Assert.Equal("write-token", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get) {
                Reads++;
                if (uri.AbsolutePath.EndsWith("/playlists")) {
                    Assert.Equal(Playlist, query["id"]);
                    return JsonResponse(new { items = new[] { new { status = new { privacyStatus = Private ? "private" : "public" } } } });
                }
                Assert.Equal("/youtube/v3/playlistItems", uri.AbsolutePath);
                Assert.Equal(Playlist, query["playlistId"]);
                return JsonResponse(new { items = Items.Select((item, position) => new { id = item.Id, snippet = new { position, resourceId = new { videoId = item.Video } } }).ToArray() });
            }

            Writes++;
            if (request.Method == HttpMethod.Delete) {
                Assert.Equal("/youtube/v3/playlistItems", uri.AbsolutePath);
                Assert.Equal(1, Items.RemoveAll(item => item.Id == query["id"]));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            if (uri.AbsolutePath.EndsWith("/playlists")) {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("private", body["status"]!["privacyStatus"]!.GetValue<string>());
                Creations++;
                return JsonResponse(new { id = Playlist });
            }

            Assert.Equal("/youtube/v3/playlistItems", uri.AbsolutePath);
            var snippet = body["snippet"]!.AsObject();
            Assert.Equal(Playlist, Str(snippet, "playlistId"));
            var video = Str(snippet["resourceId"]!.AsObject(), "videoId");
            var positionToSet = snippet["position"]!.GetValue<int>();
            var id = request.Method == HttpMethod.Put ? Str(body, "id") : (++nextId).ToString();
            if (request.Method == HttpMethod.Put)
                Assert.Equal(1, Items.RemoveAll(item => item.Id == id && item.Video == video));
            Items.Insert(positionToSet, (id, video));
            return JsonResponse(new { id });
        }

        private static HttpResponseMessage JsonResponse(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("SV_TEST_DATABASE")]
    [InlineData("SV_TEST_COCKROACH")]
    public async Task PrivatePlaylistFollowsPartyMembershipAndRankWithSeparateConsent(string environment)
    {
        var connection = Environment.GetEnvironmentVariable(environment) ?? throw new InvalidOperationException("Set " + environment + ".");
        var cockroach = environment == "SV_TEST_COCKROACH";
        var name = "songvoter_playlist_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin)) await create.ExecuteNonQueryAsync();
        try {
            var youtube = new Youtube();
            await using var app = new App(new NpgsqlConnectionStringBuilder(connection) { Database = name }.ConnectionString, youtube);
            using (var scope = app.Services.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<SVContext>();
                if (cockroach) {
                    var legacy = db.GetService<IMigrator>().GenerateScript("0", "20230829170906_AddLookup", MigrationsSqlGenerationOptions.NoTransactions);
                    foreach (var sql in legacy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        await db.Database.ExecuteSqlRawAsync(sql);
                }
                await SchemaUpgrade.Apply(db);
            }
            using var host = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var guest = app.CreateClient();
            await Login(host);
            await Login(guest);
            await Favourite(host, HostVideo);
            var guestId = await Favourite(guest, GuestVideo);
            await Favourite(guest, ExtraVideo);
            var party = await Json(await host.PostAsJsonAsync("/api/party", new { name = "Backyard party", supportedPlatforms = new[] { "youtube" } }));
            var join = $"/api/party/{Str(party, "code")}/join";

            Assert.Equal(HttpStatusCode.NoContent, (await Consent(host, playlist: false, code: "read")).StatusCode);
            var status = await Json(await host.GetAsync(Base));
            Assert.True(status["available"]!.GetValue<bool>());
            Assert.False(status["connected"]!.GetValue<bool>());
            Assert.Null(status["playlistId"]);
            Assert.False((await Sync(host))["connected"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.BadRequest, (await Consent(host, playlist: true, code: "read")).StatusCode);
            Assert.False((await Sync(host))["connected"]!.GetValue<bool>());
            Assert.Equal(0, youtube.Writes);

            Assert.Equal(HttpStatusCode.NoContent, (await Consent(host, playlist: true, code: "write")).StatusCode);
            status = await Json(await host.GetAsync(Base));
            Assert.True(status["connected"]!.GetValue<bool>());
            Assert.Null(status["playlistId"]);
            Assert.Equal(0, youtube.Reads);
            Assert.Equal(0, youtube.Writes);
            var initial = await Task.WhenAll(Sync(host), Sync(host));
            Assert.All(initial, result => Assert.Equal(Playlist, Str(result, "playlistId")));
            Assert.Equal(new[] { HostVideo }, youtube.Items.Select(i => i.Video));
            Assert.Equal(1, youtube.Creations);

            await Json(await guest.PostAsync(join, null));
            Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync(Base)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await guest.PostAsJsonAsync(Base + "/sync", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await guest.DeleteAsync(Base)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await guest.PostAsJsonAsync("/api/import/youtube/connect", new { proof = new string('a', 64), playlist = true })).StatusCode);
            await Sync(host);
            Assert.Equal(new[] { HostVideo, GuestVideo, ExtraVideo }, youtube.Items.Select(i => i.Video));
            var writes = youtube.Writes;
            await Sync(host);
            Assert.Equal(writes, youtube.Writes);

            await Json(await host.PostAsJsonAsync("/api/party/next", new { version = 0 }));
            await Json(await host.PostAsJsonAsync("/api/party/next", new { version = 1 }));
            await Json(await guest.PostAsync($"/api/party/removeVote/{guestId}", null));
            var currentItem = youtube.Items.Single(i => i.Video == GuestVideo);
            await Sync(host);
            Assert.Equal(new[] { GuestVideo, ExtraVideo, HostVideo }, youtube.Items.Select(i => i.Video));
            Assert.Equal(currentItem, youtube.Items[0]);
            Assert.Equal(writes + 1, youtube.Writes);
            writes = youtube.Writes;
            Assert.Equal(HttpStatusCode.NoContent, (await guest.PostAsync("/api/party/leave", null)).StatusCode);
            await Sync(host);
            Assert.Equal(new[] { GuestVideo, HostVideo }, youtube.Items.Select(i => i.Video));
            Assert.Equal(writes + 1, youtube.Writes);

            youtube.Private = false;
            Assert.Equal(HttpStatusCode.BadRequest, (await host.PostAsJsonAsync(Base + "/sync", new { })).StatusCode);
            writes = youtube.Writes;
            Assert.False((await Json(await host.DeleteAsync(Base)))["connected"]!.GetValue<bool>());
            Assert.False((await Sync(host))["connected"]!.GetValue<bool>());
            Assert.Equal(writes, youtube.Writes);
            Assert.True((await Json(await host.GetAsync("/api/import/youtube/lists")))["connected"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.NoContent, (await Consent(host, playlist: true, code: "write")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await host.PostAsync("/api/party/leave", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await host.GetAsync(Base)).StatusCode);
            Assert.Equal(writes, youtube.Writes);
            using var check = app.Services.CreateScope();
            var token = await check.ServiceProvider.GetRequiredService<SVContext>().Set<Oauth2Token>().SingleAsync();
            Assert.Equal(MusicImport.Marker("youtube"), token.ExternalId);
        } finally {
            NpgsqlConnection.ClearAllPools();
            var suffix = cockroach ? "CASCADE" : "WITH (FORCE)";
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" {suffix}", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<JsonObject> Sync(HttpClient host) => await Json(await host.PostAsJsonAsync(Base + "/sync", new { }));

    private static async Task<string> Favourite(HttpClient client, string video)
    {
        var song = await Json(await client.PostAsJsonAsync("/api/songs/import", new { url = "https://youtu.be/" + video }));
        var id = Str(song, "id");
        var favourites = await Json(await client.GetAsync("/api/lists/favourites"));
        await Json(await client.PostAsJsonAsync($"/api/lists/{Str(favourites, "id")}/songs", new { id }));
        return id;
    }

    private static async Task<HttpResponseMessage> Consent(HttpClient client, bool playlist, string code)
    {
        var proof = new string('a', 64);
        var started = await Json(await client.PostAsJsonAsync("/api/import/youtube/connect", new { proof, playlist }));
        Assert.Equal(playlist ? MusicImport.PlaylistScope : "https://www.googleapis.com/auth/youtube.readonly",
            QueryHelpers.ParseQuery(new Uri(Str(started, "url")).Query)["scope"]);
        var state = Str(started, "state");
        var callback = await client.GetAsync($"/api/import/youtube/callback?state={state}&code={code}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var receipt = QueryHelpers.ParseQuery(new Uri(new Uri("https://songvoter.party"), callback.Headers.Location!).Query)["receipt"].ToString();
        return await client.PostAsJsonAsync("/api/import/youtube/complete", new { state, proof, receipt });
    }
}
