using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class SocialGenerationRateLimitClassificationTests
{
    private static readonly ServiceProvider FormatterServices = CreateFormatterServices();

    [Fact]
    public async Task Large_social_body_uses_expensive_policy_without_a_pre_limit_read_and_replays_stream()
    {
        var bodyBytes = BuildBody(GenerationJobTypes.SocialGenerate, longInput: true, jobTypeFirst: false);
        var context = CreateContext(bodyBytes, authenticated: true, seekable: false);
        var stream = (TrackingReadStream)context.Request.Body;
        string? selectedPolicy = null;
        CreateGenerationJobRequest? boundRequest = null;

        var middleware = CreateMiddleware(async requestContext =>
        {
            selectedPolicy = requestContext.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName;
            Assert.Equal(0, stream.ReadCalls);
            boundRequest = await JsonSerializer.DeserializeAsync<CreateGenerationJobRequest>(
                requestContext.Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(Taslim.Api.Infrastructure.RateLimiting.ExpensiveAi, selectedPolicy);
        Assert.Equal(GenerationJobTypes.SocialGenerate, boundRequest!.JobType);
        Assert.True(boundRequest.InputJson.Length > 70_000);
        Assert.Single(context.GetEndpoint()!.Metadata.GetOrderedMetadata<EnableRateLimitingAttribute>());
    }

    [Fact]
    public async Task Small_social_body_with_job_type_after_other_properties_uses_expensive_policy_and_replays_stream()
    {
        var bodyBytes = BuildBody(GenerationJobTypes.SocialGenerate, longInput: false, jobTypeFirst: false);
        var context = CreateContext(bodyBytes, authenticated: true, seekable: false);
        string? selectedPolicy = null;
        CreateGenerationJobRequest? boundRequest = null;

        var middleware = CreateMiddleware(async requestContext =>
        {
            selectedPolicy = requestContext.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName;
            boundRequest = await JsonSerializer.DeserializeAsync<CreateGenerationJobRequest>(
                requestContext.Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(Taslim.Api.Infrastructure.RateLimiting.ExpensiveAi, selectedPolicy);
        Assert.Equal(GenerationJobTypes.SocialGenerate, boundRequest!.JobType);
        Assert.Single(context.GetEndpoint()!.Metadata.GetOrderedMetadata<EnableRateLimitingAttribute>());
    }

    [Fact]
    public async Task Ordinary_generic_job_keeps_generation_policy_and_original_body()
    {
        var bodyBytes = BuildBody("system.test", longInput: false, jobTypeFirst: false);
        var context = CreateContext(bodyBytes, authenticated: true, seekable: true);
        string? selectedPolicy = null;
        CreateGenerationJobRequest? boundRequest = null;

        var middleware = CreateMiddleware(async requestContext =>
        {
            selectedPolicy = requestContext.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName;
            boundRequest = await JsonSerializer.DeserializeAsync<CreateGenerationJobRequest>(
                requestContext.Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(Taslim.Api.Infrastructure.RateLimiting.Generation, selectedPolicy);
        Assert.Equal("system.test", boundRequest!.JobType);
        Assert.Single(context.GetEndpoint()!.Metadata.GetOrderedMetadata<EnableRateLimitingAttribute>());
    }

    [Fact]
    public async Task Unauthenticated_and_oversized_bodies_are_not_inspected_or_reclassified()
    {
        foreach (var authenticated in new[] { false, true })
        {
            var bodyBytes = BuildBody(GenerationJobTypes.SocialGenerate, longInput: false, jobTypeFirst: true);
            var context = CreateContext(bodyBytes, authenticated, seekable: false);
            var stream = (TrackingReadStream)context.Request.Body;
            if (authenticated) context.Request.ContentLength = 30_000_001;

            var middleware = CreateMiddleware(_ => Task.CompletedTask);
            await middleware.InvokeAsync(context);

            Assert.Equal(0, stream.ReadCalls);
            Assert.Equal(authenticated
                    ? Taslim.Api.Infrastructure.RateLimiting.ExpensiveAi
                    : Taslim.Api.Infrastructure.RateLimiting.Generation,
                context.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName);
        }
    }

    [Fact]
    public async Task Unknown_length_generic_body_uses_expensive_policy_without_reading_before_rate_limiting()
    {
        var bodyBytes = BuildBody(GenerationJobTypes.SocialGenerate, longInput: false, jobTypeFirst: true);
        var context = CreateContext(bodyBytes, authenticated: true, seekable: false);
        context.Request.ContentLength = null;
        var stream = (TrackingReadStream)context.Request.Body;
        var middleware = CreateMiddleware(requestContext =>
        {
            Assert.Equal(0, stream.ReadCalls);
            Assert.Equal(Taslim.Api.Infrastructure.RateLimiting.ExpensiveAi,
                requestContext.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName);
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(0, stream.ReadCalls);
    }

    [Fact]
    public async Task Malformed_small_body_retains_generic_policy_and_is_replayed_to_model_binding()
    {
        var bodyBytes = "{\"jobType\":\"social.generate\", broken"u8.ToArray();
        var context = CreateContext(bodyBytes, authenticated: true, seekable: false);
        byte[]? downstreamBody = null;

        var middleware = CreateMiddleware(async requestContext =>
        {
            using var buffer = new MemoryStream();
            await requestContext.Request.Body.CopyToAsync(buffer);
            downstreamBody = buffer.ToArray();
        });

        await middleware.InvokeAsync(context);

        Assert.Equal(Taslim.Api.Infrastructure.RateLimiting.Generation,
            context.GetEndpoint()!.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName);
        Assert.Equal(bodyBytes, downstreamBody);
    }

    private static SocialGenerationRateLimitClassificationMiddleware CreateMiddleware(RequestDelegate next)
    {
        return new SocialGenerationRateLimitClassificationMiddleware(
            next,
            FormatterServices.GetRequiredService<IOptions<MvcOptions>>(),
            FormatterServices.GetRequiredService<IModelMetadataProvider>());
    }

    private static ServiceProvider CreateFormatterServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(byte[] body, bool authenticated, bool seekable)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = FormatterServices;
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = seekable ? new MemoryStream(body) : new TrackingReadStream(body);
        if (authenticated)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("N"))],
                "test"));
        }
        context.SetEndpoint(CreateEndpoint());
        return context;
    }

    private static Endpoint CreateEndpoint()
    {
        var builder = new RouteEndpointBuilder(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("api/generation/jobs"),
            0)
        {
            DisplayName = "GenerationJobs.Create",
        };
        builder.Metadata.Add(new ControllerActionDescriptor
        {
            ControllerName = "GenerationJobs",
            ActionName = "Create",
        });
        builder.Metadata.Add(new EnableRateLimitingAttribute(Taslim.Api.Infrastructure.RateLimiting.Generation));
        return builder.Build();
    }

    private static byte[] BuildBody(string jobType, bool longInput, bool jobTypeFirst)
    {
        var workspaceId = Guid.NewGuid();
        var embedded = JsonSerializer.Serialize(new
        {
            workspaceId,
            prompt = "Announce our new customer workshop to local business owners.",
            ignoredButBounded = longInput ? new string('x', 75_000) : null,
        });
        var encodedInput = JsonSerializer.Serialize(embedded);
        var workspace = JsonSerializer.Serialize(workspaceId);
        var jobTypeJson = JsonSerializer.Serialize(jobType);
        var padding = longInput ? $",\"padding\":{JsonSerializer.Serialize(new string('p', 90_000))}" : string.Empty;
        var fields = jobTypeFirst
            ? $"{{\"jobType\":{jobTypeJson},\"workspaceId\":{workspace},\"inputJson\":{encodedInput}{padding}}}"
            : $"{{\"workspaceId\":{workspace},\"inputJson\":{encodedInput}{padding},\"jobType\":{jobTypeJson}}}";
        return System.Text.Encoding.UTF8.GetBytes(fields);
    }

    private sealed class TrackingReadStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream inner = new(bytes, writable: false);
        public int ReadCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadCalls++;
            return inner.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
