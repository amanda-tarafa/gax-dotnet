/*
 * Copyright 2026 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Google.Api.Gax.Grpc.Rest.Tests;

public class RestChannelRedirectTest
{
    private const string ServicePackage = "google.showcase.v1beta1";
    private const string RedirectServiceFullName = $"{ServicePackage}.RedirectTestService";
    private const string ResumableUploadServiceFullName = $"{ServicePackage}.ResumableUploadService";

    private static readonly Marshaller<SimpleRequest> s_requestMarshaller =
        Marshallers.Create<SimpleRequest>(req => req.ToByteArray(), SimpleRequest.Parser.ParseFrom);

    private static readonly Marshaller<SimpleResponse> s_responseMarshaller =
        Marshallers.Create<SimpleResponse>(res => res.ToByteArray(), SimpleResponse.Parser.ParseFrom);

    private static readonly Method<SimpleRequest, SimpleResponse> s_unaryGetMethod = new(
        MethodType.Unary,
        RedirectServiceFullName,
        "UnaryGet",
        s_requestMarshaller,
        s_responseMarshaller);

    private static readonly Method<SimpleRequest, SimpleResponse> s_unaryPostMethod = new(
        MethodType.Unary,
        RedirectServiceFullName,
        "UnaryPost",
        s_requestMarshaller,
        s_responseMarshaller);

    private static readonly Method<SimpleRequest, SimpleResponse> s_serverStreamingMethod = new(
        MethodType.ServerStreaming,
        RedirectServiceFullName,
        "ServerStream",
        s_requestMarshaller,
        s_responseMarshaller);

    private static readonly Method<SimpleRequest, SimpleResponse> s_resumableUploadMethod = new(
        MethodType.Unary,
        ResumableUploadServiceFullName,
        "UploadMedia",
        s_requestMarshaller,
        s_responseMarshaller);

    private static readonly FileDescriptor s_testFileDescriptor = CreateTestFileDescriptor();
    private static readonly ApiMetadata s_apiMetadata = new(ServicePackage, new[] { s_testFileDescriptor });
    private static readonly ServiceMetadata s_redirectServiceMetadata = new(
        s_testFileDescriptor.Services.Single(s => s.Name == "RedirectTestService"),
        "localhost",
        Enumerable.Empty<string>(),
        supportsScopedJwts: false,
        ApiTransports.Rest,
        s_apiMetadata);

    private static FileDescriptor CreateTestFileDescriptor()
    {
        var unaryGet = new MethodDescriptorProto
        {
            Name = "UnaryGet",
            InputType = ".google.api.gax.grpc.rest.tests.SimpleRequest",
            OutputType = ".google.api.gax.grpc.rest.tests.SimpleResponse",
            Options = new MethodOptions()
        };
        unaryGet.Options.SetExtension(AnnotationsExtensions.Http, new HttpRule { Get = "/v1/{name}" });

        var unaryPost = new MethodDescriptorProto
        {
            Name = "UnaryPost",
            InputType = ".google.api.gax.grpc.rest.tests.SimpleRequest",
            OutputType = ".google.api.gax.grpc.rest.tests.SimpleResponse",
            Options = new MethodOptions()
        };
        unaryPost.Options.SetExtension(AnnotationsExtensions.Http, new HttpRule { Post = "/v1/items", Body = "*" });

        var serverStream = new MethodDescriptorProto
        {
            Name = "ServerStream",
            InputType = ".google.api.gax.grpc.rest.tests.SimpleRequest",
            OutputType = ".google.api.gax.grpc.rest.tests.SimpleResponse",
            ServerStreaming = true,
            Options = new MethodOptions()
        };
        serverStream.Options.SetExtension(AnnotationsExtensions.Http, new HttpRule { Post = "/v1/stream", Body = "*" });

        var uploadMedia = new MethodDescriptorProto
        {
            Name = "UploadMedia",
            InputType = ".google.api.gax.grpc.rest.tests.SimpleRequest",
            OutputType = ".google.api.gax.grpc.rest.tests.SimpleResponse",
            Options = new MethodOptions()
        };
        uploadMedia.Options.SetExtension(AnnotationsExtensions.Http, new HttpRule { Post = "/v1beta1/media/upload", Body = "*" });

        var fileProto = new FileDescriptorProto
        {
            Name = "redirect_test_service.proto",
            Package = ServicePackage,
            Dependency = { TestServiceReflection.Descriptor.Name, HttpRule.Descriptor.File.Name },
            Service =
            {
                new ServiceDescriptorProto
                {
                    Name = "RedirectTestService",
                    Method = { unaryGet, unaryPost, serverStream }
                },
                new ServiceDescriptorProto
                {
                    Name = "ResumableUploadService",
                    Method = { uploadMedia }
                }
            }
        };

        return FileDescriptor.FromGeneratedCode(
            fileProto.ToByteArray(),
            new[] { TestServiceReflection.Descriptor, HttpRule.Descriptor.File },
            new GeneratedClrTypeInfo(null, null, null));
    }

    private static CallOptions CreateCallOptionsWithHeaders()
    {
        var headers = new Metadata
        {
            { "x-goog-api-key", "test-api-key" },
            { "x-goog-user-project", "test-project" },
            { "x-goog-encryption-key", "test-encryption-key" },
            { "authorization", "Bearer test-bearer-token" }
        };
        return new CallOptions(headers: headers);
    }

    private static RestChannel CreateDefaultRestChannel(string endpoint) =>
        (RestChannel) RestGrpcAdapter.Default.CreateChannel(
            s_redirectServiceMetadata,
            endpoint,
            ChannelCredentials.Insecure,
            GrpcChannelOptions.Empty);

    private static void AssertRedirectErrorHygiene(RpcException ex, int statusCode, string originBBaseUri, string redirectTargetUrl, string redirectBody)
    {
        string expectedDetail = $"Unexpected HTTP status code {statusCode}.";
        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal(expectedDetail, ex.Status.Detail);

        string exceptionText = ex.ToString();
        Assert.DoesNotContain(originBBaseUri, exceptionText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(redirectTargetUrl, exceptionText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(redirectBody, exceptionText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test-api-key", exceptionText, StringComparison.Ordinal);
        Assert.DoesNotContain("test-project", exceptionText, StringComparison.Ordinal);
        Assert.DoesNotContain("test-encryption-key", exceptionText, StringComparison.Ordinal);
        Assert.DoesNotContain("test-bearer-token", exceptionText, StringComparison.Ordinal);

        var rpcStatus = ex.GetRpcStatus();
        Assert.NotNull(rpcStatus);
        Assert.Equal((int) StatusCode.Unknown, rpcStatus.Code);
        Assert.Equal(expectedDetail, rpcStatus.Message);
        Assert.Empty(rpcStatus.Details);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task UnaryGet_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}redirected/resource?token=query-value";
        const string redirectBody = "<html><body>Redirecting</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var call = channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        var status = call.GetStatus();
        Assert.Equal(StatusCode.Unknown, status.StatusCode);
        Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Detail);

        var originARequest = Assert.Single(originA.Requests);
        Assert.Equal("GET", originARequest.Method);
        Assert.Equal("test-api-key", originARequest.Headers["x-goog-api-key"]);
        Assert.Equal("test-project", originARequest.Headers["x-goog-user-project"]);
        Assert.Equal("test-encryption-key", originARequest.Headers["x-goog-encryption-key"]);
        Assert.Equal("Bearer test-bearer-token", originARequest.Headers["authorization"]);
        Assert.Empty(originB.Requests);
    }

    [Fact]
    public async Task UnaryGet_SameOriginRelativeLocation_DoesNotFollowRedirect()
    {
        const string relativeTarget = "/v1/other-path";
        const string redirectBody = "<html><body>Relative redirect</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            302,
            redirectBody,
            new Dictionary<string, string> { { "Location", relativeTarget } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var call = channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertRedirectErrorHygiene(ex, 302, originA.BaseUri, relativeTarget, redirectBody);
        Assert.Single(originA.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task UnaryPost_DoesNotFollowRedirect_AndDoesNotForwardBody(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}redirected/items";
        const string redirectBody = "<html><body>Moved permanently</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var call = channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryPostMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "post-payload" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        var originARequest = Assert.Single(originA.Requests);
        Assert.Equal("POST", originARequest.Method);
        Assert.Contains("post-payload", originARequest.Body, StringComparison.Ordinal);
        Assert.Empty(originB.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ServerStreaming_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "[]"));
        string targetUrl = $"{originB.BaseUri}redirected/stream";
        const string redirectBody = "<html><body>Stream moved</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(
            s_serverStreamingMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "stream-item" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        var status = call.GetStatus();
        Assert.Equal(StatusCode.Unknown, status.StatusCode);
        Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Detail);

        Assert.Single(originA.Requests);
        Assert.Empty(originB.Requests);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_Start_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}upload/redirected";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) channel.CreateCallInvoker(), s_resumableUploadMethod);

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.StartAsync(new SimpleRequest { Name = "upload-item" }, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        Assert.Single(originA.Requests);
        Assert.Empty(originB.Requests);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_ChunkUpload_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}upload/session123";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) channel.CreateCallInvoker(), s_resumableUploadMethod);
        var chunk = new ResumableUploadChunk(Encoding.UTF8.GetBytes("chunk-payload"), bufferOffset: 0, count: 13, uploadOffset: 0);
        var request = new ResumableUploadRequest(new Uri($"{originA.BaseUri}upload/session123"), chunk);

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.UploadChunkAsync(request, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        var originARequest = Assert.Single(originA.Requests);
        Assert.Equal("chunk-payload", originARequest.Body);
        Assert.Empty(originB.Requests);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_QueryOffset_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}upload/session123";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            redirectBody,
            new Dictionary<string, string> { { "Location", targetUrl } }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) channel.CreateCallInvoker(), s_resumableUploadMethod);
        var request = new ResumableUploadRequest(new Uri($"{originA.BaseUri}upload/session123"));

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.QueryOffsetAsync(request, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertRedirectErrorHygiene(ex, statusCode, originB.BaseUri, targetUrl, redirectBody);

        Assert.Single(originA.Requests);
        Assert.Empty(originB.Requests);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(304)]
    [InlineData(307)]
    [InlineData(308)]
    public void CreateRpcStatus_RedirectShortCircuitsBeforeJsonParsing(int statusCode)
    {
        const string jsonErrorBody = "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"retry me\"}}";

        var status = ReadHttpResponseMessage.CreateRpcStatus((HttpStatusCode) statusCode, jsonErrorBody);

        Assert.Equal((int) StatusCode.Unknown, status.Code);
        Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Message);
        Assert.Empty(status.Details);
    }

    [Fact]
    public async Task UnaryGet_RedirectWithJsonErrorBody_ReturnsUnknownWithoutJsonStatusMessage()
    {
        const string jsonErrorBody = "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"retry me\"}}";
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        string targetUrl = $"{originB.BaseUri}redirected";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            302,
            jsonErrorBody,
            new Dictionary<string, string>
            {
                { "Location", targetUrl },
                { "Content-Type", "application/json" }
            }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var call = channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertRedirectErrorHygiene(ex, 302, originB.BaseUri, targetUrl, jsonErrorBody);
        Assert.DoesNotContain("retry me", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(originB.Requests);
    }

    [Fact]
    public async Task ApiCall_WithRetryOnUnavailable_RedirectWithUnavailableJson_DoesNotRetry()
    {
        const string jsonErrorBody = "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"retry me\"}}";
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{\"name\":\"ok\"}"));
        string targetUrl = $"{originB.BaseUri}redirected";
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            302,
            jsonErrorBody,
            new Dictionary<string, string>
            {
                { "Location", targetUrl },
                { "Content-Type", "application/json" }
            }));

        var channel = CreateDefaultRestChannel(originA.BaseUri);
        var callInvoker = channel.CreateCallInvoker();
        var retrySettings = new RetrySettings(
            maxAttempts: 3,
            initialBackoff: TimeSpan.FromMilliseconds(1),
            maxBackoff: TimeSpan.FromMilliseconds(5),
            backoffMultiplier: 1.0,
            retryFilter: RetrySettings.FilterForStatusCodes(StatusCode.Unavailable),
            backoffJitter: RetrySettings.NoJitter);
        var baseSettings = CallSettings.FromRetry(retrySettings);
        var apiCall = ApiCall.Create(
            s_unaryGetMethod.Name,
            (SimpleRequest req, CallOptions opts) => callInvoker.AsyncUnaryCall(s_unaryGetMethod, host: null, opts, req),
            (SimpleRequest req, CallOptions opts) => callInvoker.BlockingUnaryCall(s_unaryGetMethod, host: null, opts, req),
            baseSettings,
            SystemClock.Instance)
            .WithRetry(SystemClock.Instance, SystemScheduler.Instance, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<RpcException>(() => apiCall.Async(new SimpleRequest { Name = "item1" }, null));

        AssertRedirectErrorHygiene(ex, 302, originB.BaseUri, targetUrl, jsonErrorBody);
        Assert.DoesNotContain("retry me", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(originA.Requests);
        Assert.Empty(originB.Requests);
    }

    [Fact]
    public async Task ReadResponseAsync_RedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var handler = new StaticResponseHandler(HttpStatusCode.Found, () => null);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var channel = new RestChannel(serviceCollection, "https://example.test", ChannelCredentials.Insecure, GrpcChannelOptions.Empty, httpClient);

        var call = channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
        Assert.Equal(StatusCode.Unknown, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task ReadResponseAsync_NonRedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var handler = new StaticResponseHandler(HttpStatusCode.ServiceUnavailable, () => null);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var channel = new RestChannel(serviceCollection, "https://example.test", ChannelCredentials.Insecure, GrpcChannelOptions.Empty, httpClient);

        var call = channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
        Assert.Equal(StatusCode.Unavailable, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task ServerStreaming_RedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var handler = new StaticResponseHandler(HttpStatusCode.Found, () => null);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var channel = new RestChannel(serviceCollection, "https://example.test", ChannelCredentials.Insecure, GrpcChannelOptions.Empty, httpClient);

        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(s_serverStreamingMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
    }

    [Fact]
    public async Task ServerStreaming_RedirectWithUnreadableContent_ShortCircuitsWithoutReadingBody()
    {
        var content = new UnreadableHttpContent();
        using var handler = new StaticResponseHandler(HttpStatusCode.Found, () => content);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var channel = new RestChannel(serviceCollection, "https://example.test", ChannelCredentials.Insecure, GrpcChannelOptions.Empty, httpClient);

        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(s_serverStreamingMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
        Assert.Equal(StatusCode.Unknown, call.GetStatus().StatusCode);
        Assert.True(content.IsDisposed);
    }

    [Fact]
    public async Task CreateDefaultHttpClient_DisablesAutoRedirects()
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "ok"));
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            302,
            "redirect",
            new Dictionary<string, string> { { "Location", $"{originB.BaseUri}next" } }));

        var baseAddress = new Uri(originA.BaseUri);
        using var client = RestChannel.CreateDefaultHttpClient(baseAddress);

        Assert.Equal(baseAddress, client.BaseAddress);
        using var response = await client.GetAsync("/v1/item1");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Single(originA.Requests);
        Assert.Empty(originB.Requests);
    }

    [Fact]
    public async Task CustomHttpClient_IsUsedByRestChannel()
    {
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            200,
            "{\"name\":\"custom-ok\"}",
            new Dictionary<string, string> { { "Content-Type", "application/json" } }));

        using var customHandler = new HttpClientHandler();
        if (customHandler.SupportsRedirectConfiguration)
        {
            customHandler.AllowAutoRedirect = false;
        }
        using var customHttpClient = new HttpClient(customHandler) { BaseAddress = new Uri(originA.BaseUri) };
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var channel = new RestChannel(serviceCollection, originA.BaseUri, ChannelCredentials.Insecure, GrpcChannelOptions.Empty, customHttpClient);

        var response = await channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" }).ResponseAsync;

        Assert.Equal("custom-ok", response.Name);
        Assert.Single(originA.Requests);
    }

    private sealed class StaticResponseHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly Func<HttpContent> _contentFactory;

        public StaticResponseHandler(HttpStatusCode statusCode, Func<HttpContent> contentFactory) =>
            (_statusCode, _contentFactory) = (statusCode, contentFactory);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_statusCode) { Content = _contentFactory() });
    }

    private sealed class UnreadableHttpContent : HttpContent
    {
        public bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            throw new IOException("simulated read failure");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            throw new IOException("simulated read failure");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class RecordedHttpRequest
    {
        public string Method { get; }
        public string Target { get; }
        public IReadOnlyDictionary<string, string> Headers { get; }
        public string Body { get; }

        public RecordedHttpRequest(string method, string target, IReadOnlyDictionary<string, string> headers, string body)
        {
            Method = method;
            Target = target;
            Headers = headers;
            Body = body;
        }
    }

    private sealed class HttpResponseSpec
    {
        public int StatusCode { get; }
        public string Body { get; }
        public IReadOnlyDictionary<string, string> Headers { get; }

        public HttpResponseSpec(int statusCode, string body, IReadOnlyDictionary<string, string> headers = null)
        {
            StatusCode = statusCode;
            Body = body;
            Headers = headers;
        }
    }

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<RecordedHttpRequest, HttpResponseSpec> _handler;
        private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();
        private readonly ConcurrentDictionary<Task, byte> _activeHandlers = new();
        private readonly Task _acceptLoop;

        public string BaseUri { get; }
        public ConcurrentQueue<RecordedHttpRequest> Requests { get; } = new();

        public LoopbackHttpServer(Func<RecordedHttpRequest, HttpResponseSpec> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint) _listener.LocalEndpoint).Port;
            BaseUri = $"http://127.0.0.1:{port}/";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                if (_cts.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                _activeClients.TryAdd(client, 0);
                var handlerTask = HandleClientAsync(client);
                _activeHandlers.TryAdd(handlerTask, 0);
                _ = handlerTask.ContinueWith(t => _activeHandlers.TryRemove(t, out _), TaskScheduler.Default);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    var request = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                    if (request is null)
                    {
                        return;
                    }
                    Requests.Enqueue(request);
                    var spec = _handler(request);
                    await WriteResponseAsync(stream, spec, _cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort cleanup on server shutdown or client abort.
            }
            finally
            {
                _activeClients.TryRemove(client, out _);
            }
        }

        private static async Task<RecordedHttpRequest> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }
                ms.Write(buffer, 0, read);
                headerEnd = FindHeaderEnd(ms.GetBuffer(), (int) ms.Length);
            }

            string headerBlock = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
            string[] lines = headerBlock.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] requestLine = lines[0].Split(' ');
            string method = requestLine[0];
            string target = requestLine.Length > 1 ? requestLine[1] : "/";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string key = lines[i].Substring(0, colon).Trim();
                    string value = lines[i].Substring(colon + 1).Trim();
                    headers[key] = headers.TryGetValue(key, out string existing) ? $"{existing}, {value}" : value;
                }
            }

            int bodyStart = headerEnd + 4;
            int contentLength = 0;
            if (headers.TryGetValue("Content-Length", out string contentLengthValue))
            {
                int.TryParse(contentLengthValue, out contentLength);
            }

            while (ms.Length - bodyStart < contentLength)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                ms.Write(buffer, 0, read);
            }

            string body = contentLength > 0
                ? Encoding.UTF8.GetString(ms.GetBuffer(), bodyStart, Math.Min(contentLength, (int) ms.Length - bodyStart))
                : string.Empty;

            return new RecordedHttpRequest(method, target, headers, body);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, HttpResponseSpec spec, CancellationToken cancellationToken)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(spec.Body ?? string.Empty);
            var sb = new StringBuilder();
            sb.Append($"HTTP/1.1 {spec.StatusCode} {GetReasonPhrase(spec.StatusCode)}\r\n");
            if (spec.Headers != null)
            {
                foreach (var kvp in spec.Headers)
                {
                    sb.Append($"{kvp.Key}: {kvp.Value}\r\n");
                }
            }
            sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
            sb.Append("Connection: close\r\n");
            sb.Append("\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, cancellationToken).ConfigureAwait(false);
            if (bodyBytes.Length > 0)
            {
                await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, cancellationToken).ConfigureAwait(false);
            }
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private static int FindHeaderEnd(byte[] bytes, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static string GetReasonPhrase(int statusCode) => statusCode switch
        {
            200 => "OK",
            300 => "Multiple Choices",
            301 => "Moved Permanently",
            302 => "Found",
            303 => "See Other",
            304 => "Not Modified",
            307 => "Temporary Redirect",
            308 => "Permanent Redirect",
            _ => "Status"
        };

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            foreach (var client in _activeClients.Keys)
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // Ignore cleanup errors during shutdown.
                }
            }
            try
            {
                Task.WhenAll(_activeHandlers.Keys).Wait(TimeSpan.FromSeconds(1));
                _acceptLoop.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Ignore cancellation during shutdown.
            }
            _cts.Dispose();
        }
    }
}
