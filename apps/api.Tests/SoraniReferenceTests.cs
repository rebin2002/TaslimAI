using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Taslim.Api.Benchmarking;
using Taslim.Api.Files;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class SoraniReferenceTests
{
    private static byte[] Example()
    {
        using var buffer = new MemoryStream();
        using var wav = new BinaryWriter(buffer);
        wav.Write("RIFF"u8); wav.Write(32036); wav.Write("WAVEfmt "u8); wav.Write(16);
        wav.Write((short)1); wav.Write((short)1); wav.Write(8000); wav.Write(16000);
        wav.Write((short)2); wav.Write((short)16); wav.Write("data"u8); wav.Write(32000);
        wav.Write(new byte[32000]);
        return buffer.ToArray();
    }

    private sealed class Supplier(string speaker) : HttpMessageHandler, IProviderUrlPolicy
    {
        public int Renders;
        public bool RejectUpload;
        public Task EnsureSafeAsync(Uri uri, CancellationToken ct = default) => throw new InvalidOperationException();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            var url = req.RequestUri!;
            if (url.Host == "www.kurdishtts.com")
            {
                Assert.Null(req.Headers.Authorization);
                Assert.Equal("tts-fixture", req.Headers.GetValues("x-api-key").Single());
                var data = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(speaker, data.GetProperty("speaker_id").GetString());
                Assert.Equal("sorani", data.GetProperty("dialect").GetString());
                Assert.Equal("v6", data.GetProperty("model_version").GetString());
                Assert.Equal("بەڵێ", data.GetProperty("text").GetString());
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Example()) };
            }
            Assert.Equal("api.sand.ai", url.Host);
            Assert.False(req.Headers.Contains("x-api-key"));
            Assert.Equal("sand-fixture", req.Headers.Authorization?.Parameter);
            if (url.AbsolutePath == "/v1/assets")
            {
                var part = Assert.Single(Assert.IsType<MultipartFormDataContent>(req.Content));
                Assert.Equal(Example(), await part.ReadAsByteArrayAsync(ct));
                return RejectUpload ? new(HttpStatusCode.BadRequest) :
                    new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = 9133333333333333311L }) };
            }
            Assert.Equal("/v2/generations", url.AbsolutePath);
            Renders++;
            var job = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.True(job.GetProperty("generateAudio").GetBoolean());
            Assert.False(job.GetProperty("enhancePrompt").GetBoolean());
            var parts = job.GetProperty("parts");
            Assert.Equal(2, parts.GetArrayLength());
            Assert.Equal("Close-up", parts[0].GetProperty("text").GetString());
            Assert.Equal("reference_audio", parts[1].GetProperty("type").GetString());
            Assert.Equal("9133333333333333311", parts[1].GetProperty("audio").GetProperty("assetId").GetString());
            return new(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { id = "9812" }) };
        }
    }

    [Theory]
    [InlineData("Zana", "global_1")]
    [InlineData("Bahar", "global_2")]
    public async Task Only_send_the_previewed_sorani_wav_to_magi_without_fallback(string voice, string speaker)
    {
        using var net = new Supplier(speaker);
        using var http = new HttpClient(net);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["SAND_API_KEY"] = "sand-fixture";
        config["KURDISH_TTS_KEY"] = "tts-fixture";
        var provider = new ModelTestProvider(http, config, net);
        var keys = new EphemeralDataProtectionProvider();
        var owner = Guid.NewGuid();
        var wav = await provider.PreviewSorani(new(voice, "بەڵێ"), default);
        Assert.Equal(2d, SoraniTrack.Duration(wav));
        Assert.Equal(0d, SoraniTrack.Duration(wav[..^1]));
        Assert.False(SoraniTrack.ValidLine("[voice:global_3]"));
        var track = SoraniTrack.Issue(keys, owner, voice, wav);
        Assert.True(track.Matches(keys, owner));
        Assert.False(track.Matches(keys, Guid.NewGuid()));
        var tampered = wav.ToArray();
        tampered[^1] = 88;
        Assert.False((track with { Wav = tampered }).Matches(keys, owner));
        Assert.False((track with { Voice = voice == "Zana" ? "Bahar" : "Zana" }).Matches(keys, owner));
        var input = new TestVideoInput("Close-up", 5, "16:9", true, ["magi-2"], track);
        Assert.False(ModelTestProvider.Valid(input with { Audio = false }));
        Assert.False(ModelTestProvider.Valid(input with { Models = [ModelTestProvider.Catalog[0].Id] }));
        Assert.False(ModelTestProvider.Valid(input with { Models = ["magi-2", ModelTestProvider.Catalog[0].Id] }));
        Assert.NotEqual(ModelTestLedger.ScenarioHash(input), ModelTestLedger.ScenarioHash(input with { Sorani = null }));
        Assert.Equal(.40m, Assert.Single(ModelTestLedger.Prices(input)).Reserve);
        var model = ModelTestProvider.Catalog.Single(x => x.Sand);
        net.RejectUpload = true;
        Assert.Equal("reference", (await provider.SubmitAsync(model, input, default)).Error);
        Assert.Equal(0, net.Renders);
        net.RejectUpload = false;
        Assert.Equal("9812", (await provider.SubmitAsync(model, input, default)).Ticket);
        Assert.Equal(1, net.Renders);
    }
}
