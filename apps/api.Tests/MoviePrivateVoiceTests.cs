using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MoviePrivateVoiceTests
{
    private sealed class Provider : HttpMessageHandler
    {
        public readonly Guid RemoteId = Guid.NewGuid();
        public int Creates;
        public readonly TaskCompletionSource AllowReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Guid speech = Guid.NewGuid();
        public int Syntheses;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/voices")
            {
                Creates++;
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                Assert.StartsWith("data:audio/wav;base64,", body.GetProperty("from").GetProperty("audio").GetString());
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = RemoteId }) };
            }
            if (request.RequestUri!.AbsolutePath == "/v1/text_to_speech")
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
                Assert.Equal("custom", payload.GetProperty("voice").GetProperty("type").GetString());
                Assert.Equal(RemoteId, payload.GetProperty("voice").GetProperty("id").GetGuid());
                Syntheses++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = speech }) };
            }
            if (request.RequestUri.AbsolutePath == "/v1/tasks/" + speech)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = speech, status = "SUCCEEDED", output = new[] { "https://1.1.1.1/dialogue.wav" } }) };
            if (request.RequestUri.AbsolutePath == "/dialogue.wav")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Sample(1)) };
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/voices/" + RemoteId, request.RequestUri!.AbsolutePath);
            await AllowReady.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = RemoteId, status = "READY" }) };
        }
    }

    private sealed class Factory : MovieOperationalApiFactory
    {
        public readonly Provider Remote = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MovieVideoOptions>(o => { o.Enabled = true; o.ProviderKey = "runway"; o.ApiKey = "fixture"; });
                services.PostConfigure<MovieDialogueVoiceOptions>(o => { o.Enabled = true; o.ProviderKey = "runway"; });
                services.AddHttpClient<RunwayMovieVideoProvider>().ConfigurePrimaryHttpMessageHandler(() => Remote);
            });
        }
    }

    private static byte[] Sample(int seconds = 10)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        int frames = MoviePrivateVoices.Rate * seconds;
        writer.Write("RIFF"u8); writer.Write(36 + frames * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(MoviePrivateVoices.Rate);
        writer.Write(MoviePrivateVoices.Rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(frames * 2);
        for (int i = 0; i < frames; i++) writer.Write((short)(3000 * Math.Sin(i * 0.1)));
        return buffer.ToArray();
    }

    [Fact]
    public async Task Private_voice_stays_owner_only_and_cannot_replace_an_approved_scripted_voice()
    {
        using var factory = new Factory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        var movie = await MovieOperationalFixtures.CreateFullMovieAsync(owner);
        var second = await MovieOperationalFixtures.RegisterAsync(other, "Another filmmaker");
        var projectId = movie.Project.Project.Id;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember { Id = Guid.NewGuid(), WorkspaceId = movie.Owner.PersonalWorkspace.Id,
            UserId = second.User.Id, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await MovieOperationalFixtures.PostAsync<MovieTeamMemberDto>(owner, $"/api/movie-studio/projects/{projectId}/collaboration/team",
            new { userId = second.User.Id, role = MovieTeamRoles.Editor, permissions = Array.Empty<string>() });
        var id = Guid.NewGuid();
        var cast = "private:" + id;
        var sample = Sample();
        var baseUrl = "/api/movie-studio/private-voices";
        var quote = await owner.GetFromJsonAsync<JsonElement>($"{baseUrl}/quote?movieId={projectId}");
        var maximum = quote.GetProperty("maximumUsd").GetDecimal();
        Assert.True(maximum > 0);
        async Task<HttpResponseMessage> Upload(bool consent, decimal price)
        {
            var csrf = await owner.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl);
            request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(projectId.ToString()), "movieId");
            form.Add(new StringContent(id.ToString()), "requestId");
            form.Add(new StringContent("My voice"), "name");
            form.Add(new StringContent(consent.ToString()), "consent");
            form.Add(new StringContent(price.ToString(System.Globalization.CultureInfo.InvariantCulture)), "maximumUsd");
            form.Add(new ByteArrayContent(sample), "sample", "recording.wav");
            request.Content = form;
            return await owner.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(false, maximum)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Upload(true, 0)).StatusCode);
        using var accepted = await Upload(true, maximum);
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await Upload(true, maximum)).StatusCode);
        var row = await db.Set<MovieAccountVoice>().AsNoTracking().SingleAsync(v => v.Id == id);
        var job = await db.GenerationJobs.AsNoTracking().SingleAsync(j => j.Id == row.JobId);
        async Task<JsonElement> Voices(HttpClient client) =>
            (await client.GetFromJsonAsync<JsonElement>("/api/movie-studio/dialogue/voices")).GetProperty("privateVoices");
        Assert.Equal("processing", (await Voices(owner))[0].GetProperty("status").GetString());
        Assert.Empty((await Voices(other)).EnumerateArray());
        var handler = scope.ServiceProvider.GetRequiredService<MovieVoiceEnrollmentHandler>();
        factory.Remote.AllowReady.SetResult();
        async Task WaitForSuccess(Guid jobId)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                var current = await db.GenerationJobs.AsNoTracking().SingleAsync(j => j.Id == jobId, timeout.Token);
                if (current.Status == GenerationJobStatus.Succeeded) return;
                Assert.True(current.Status is not (GenerationJobStatus.Failed or GenerationJobStatus.Cancelled), current.ErrorCode);
                await Task.Delay(100, timeout.Token);
            }
        }
        await WaitForSuccess(job.Id);
        await handler.ExecuteAsync(job, new Progress<int>(), default);
        Assert.Equal(1, factory.Remote.Creates);
        var owned = Assert.Single((await Voices(owner)).EnumerateArray());
        Assert.Equal("ready", owned.GetProperty("status").GetString());
        Assert.Equal(cast, owned.GetProperty("id").GetString());
        Assert.Empty((await Voices(other)).EnumerateArray());
        using var playable = await owner.GetAsync($"{baseUrl}/{id}/sample");
        Assert.Equal(sample, await playable.Content.ReadAsByteArrayAsync());
        Assert.True(playable.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{baseUrl}/{id}/sample")).StatusCode);
        var character = new { name = "Lead", description = "The lead", castVoiceId = cast };
        var path = $"/api/movie-studio/projects/{projectId}/characters";
        Assert.Equal(HttpStatusCode.BadRequest, (await MovieOperationalFixtures.SendWithCsrfAsync(other, HttpMethod.Post, path, character)).StatusCode);
        var actor = await MovieOperationalFixtures.PostAsync<MovieCharacterDto>(owner, path, character);
        Assert.Equal(cast, actor.CastVoiceId);
        var line = await MovieOperationalFixtures.PostAsync<JsonElement>(owner, $"/api/movie-studio/shots/{movie.Shot.Id}/dialogue",
            new { lineId = Guid.NewGuid(), movieCharacterId = actor.Id, text = "Welcome home.", language = "en", startMilliseconds = 0, endMilliseconds = 1500 });
        var lineId = line.GetProperty("id").GetGuid();
        var endpoint = $"/api/movie-studio/dialogue/{lineId}";
        var ownerQuote = await owner.GetFromJsonAsync<JsonElement>(endpoint + "/quote");
        // An older private cast is still accessible to its owner. It no longer
        // qualifies for a new scripted take, even with a client-supplied price.
        Assert.False(ownerQuote.TryGetProperty("estimatedUsd", out var price) && price.ValueKind == JsonValueKind.Number);
        Assert.False(ownerQuote.TryGetProperty("castVoiceId", out var voice) && voice.ValueKind == JsonValueKind.String);
        var otherQuote = await other.GetFromJsonAsync<JsonElement>(endpoint + "/quote");
        Assert.False(otherQuote.TryGetProperty("castVoiceId", out var foreignVoice) && foreignVoice.ValueKind == JsonValueKind.String);
        var denied = await MovieOperationalFixtures.SendWithCsrfAsync(other, HttpMethod.Post, endpoint + "/takes",
            new { maximumEstimatedUsd = 1m, expectedCastVoiceId = cast }, idempotencyKey: Guid.NewGuid().ToString());
        Assert.False(denied.IsSuccessStatusCode);
        var blocked = await MovieOperationalFixtures.SendWithCsrfAsync(owner, HttpMethod.Post, endpoint + "/takes",
            new { maximumEstimatedUsd = 1m, expectedCastVoiceId = cast }, idempotencyKey: Guid.NewGuid().ToString());
        Assert.False(blocked.IsSuccessStatusCode);
        Assert.Contains("MOVIE_CAST_VOICE_REQUIRED", await blocked.Content.ReadAsStringAsync());
        Assert.False(await db.GenerationJobs.AsNoTracking().AnyAsync(j => j.JobType == GenerationJobTypes.MovieDialogueVoiceGenerate));
        Assert.Equal(0, factory.Remote.Syntheses);
        Assert.Null(await MoviePrivateVoices.ResolveAsync(db, second.User.Id, cast, default));
        Assert.Equal(factory.Remote.RemoteId.ToString(), (await MoviePrivateVoices.ResolveAsync(db, movie.Owner.User.Id, cast, default))!.Voice);
    }
}
