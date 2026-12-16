/*
 * Copyright 2026 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using Google.Api.Gax.Grpc.Tests;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Google.Api.Gax.Grpc.Rest.Tests;

public class RestChannelTest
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

    private static RestChannelScope CreateChannelScope(
        Func<RecordedHttpRequest, HttpResponseMessage> responseFactory,
        string endpoint = "https://origin-a.example/") =>
        new RestChannelScope(responseFactory, endpoint);

    private static HttpResponseMessage CreateRedirectResponse(int statusCode, string location, string body, string contentType = "text/html")
    {
        var response = new HttpResponseMessage((HttpStatusCode) statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType)
        };
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    private static void AssertGenericRedirectException(RpcException ex, int statusCode, string redirectTargetUrl, string redirectBody)
    {
        string expectedDetail = $"Unexpected HTTP status code {statusCode}.";
        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal(expectedDetail, ex.Status.Detail);

        string exceptionText = ex.ToString();
        Assert.DoesNotContain("origin-b.example", exceptionText, StringComparison.OrdinalIgnoreCase);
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

    [Fact]
    public void CreateDefaultHttpClientHandler_DisablesAutoRedirect()
    {
        using var handler = RestChannel.CreateDefaultHttpClientHandler();
        if (handler.SupportsRedirectConfiguration)
        {
            Assert.False(handler.AllowAutoRedirect);
        }
    }

    [Fact]
    public void CreateDefaultHttpClient_NullBaseAddress_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => RestChannel.CreateDefaultHttpClient(null));
    }

    [Fact]
    public void CreateDefaultHttpClient_RelativeBaseAddress_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => RestChannel.CreateDefaultHttpClient(new Uri("/v1/relative", UriKind.Relative)));
    }

    [Fact]
    public void CreateDefaultHttpClient_ValidBaseAddress_SetsBaseAddress()
    {
        var baseAddress = new Uri("https://origin-a.example/");
        using var client = RestChannel.CreateDefaultHttpClient(baseAddress);
        Assert.Equal(baseAddress, client.BaseAddress);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task UnaryGet_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/redirected/resource?token=query-value";
        const string redirectBody = "<html><body>Redirecting</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);
        var status = call.GetStatus();
        Assert.Equal(StatusCode.Unknown, status.StatusCode);
        Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Detail);

        var recordedRequest = Assert.Single(scope.Handler.Requests);
        Assert.Equal(HttpMethod.Get, recordedRequest.Method);
        Assert.Equal("test-api-key", recordedRequest.Headers["x-goog-api-key"]);
        Assert.Equal("test-project", recordedRequest.Headers["x-goog-user-project"]);
        Assert.Equal("test-encryption-key", recordedRequest.Headers["x-goog-encryption-key"]);
        Assert.Equal("Bearer test-bearer-token", recordedRequest.Headers["authorization"]);
    }

    [Fact]
    public async Task UnaryGet_SameOriginRelativeLocation_DoesNotFollowRedirect()
    {
        const string relativeTarget = "/v1/other-path";
        const string redirectBody = "<html><body>Relative redirect</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(302, relativeTarget, redirectBody));

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertGenericRedirectException(ex, 302, relativeTarget, redirectBody);
        Assert.Single(scope.Handler.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task UnaryPost_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/redirected/items";
        const string redirectBody = "<html><body>Moved permanently</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryPostMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "post-payload" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);

        var recordedRequest = Assert.Single(scope.Handler.Requests);
        Assert.Equal(HttpMethod.Post, recordedRequest.Method);
        Assert.Contains("post-payload", recordedRequest.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ServerStreaming_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/redirected/stream";
        const string redirectBody = "<html><body>Stream moved</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        using var call = scope.Channel.CreateCallInvoker().AsyncServerStreamingCall(
            s_serverStreamingMethod, host: null, CreateCallOptionsWithHeaders(), new SimpleRequest { Name = "stream-item" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);
        var status = call.GetStatus();
        Assert.Equal(StatusCode.Unknown, status.StatusCode);
        Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Detail);
        Assert.Single(scope.Handler.Requests);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_Start_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/upload/redirected";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) scope.Channel.CreateCallInvoker(), s_resumableUploadMethod);

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.StartAsync(new SimpleRequest { Name = "upload-item" }, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);
        Assert.Single(scope.Handler.Requests);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_ChunkUpload_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/upload/session123";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) scope.Channel.CreateCallInvoker(), s_resumableUploadMethod);
        var chunk = new ResumableUploadChunk(Encoding.UTF8.GetBytes("chunk-payload"), bufferOffset: 0, count: 13, uploadOffset: 0);
        var request = new ResumableUploadRequest(new Uri("https://origin-a.example/upload/session123"), chunk);

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.UploadChunkAsync(request, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);

        var recordedRequest = Assert.Single(scope.Handler.Requests);
        Assert.Equal("chunk-payload", recordedRequest.Body);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ResumableUpload_QueryOffset_RedirectResponse_DoesNotFollowRedirect(int statusCode)
    {
        const string targetUrl = "https://origin-b.example/upload/session123";
        const string redirectBody = "<html><body>Redirect</body></html>";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(statusCode, targetUrl, redirectBody));

        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) scope.Channel.CreateCallInvoker(), s_resumableUploadMethod);
        var request = new ResumableUploadRequest(new Uri("https://origin-a.example/upload/session123"));

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.QueryOffsetAsync(request, CreateCallOptionsWithHeaders()).ResponseAsync);
        AssertGenericRedirectException(ex, statusCode, targetUrl, redirectBody);
        Assert.Single(scope.Handler.Requests);
    }

    [Fact]
    public async Task UnaryGet_RedirectWithJsonErrorBody_ReturnsUnknownWithoutJsonStatusMessage()
    {
        const string jsonErrorBody = "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"retry me\"}}";
        const string targetUrl = "https://origin-b.example/redirected";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(302, targetUrl, jsonErrorBody, "application/json"));

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        AssertGenericRedirectException(ex, 302, targetUrl, jsonErrorBody);
        Assert.DoesNotContain("retry me", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(scope.Handler.Requests);
    }

    [Fact]
    public async Task ApiCall_WithRetryOnUnavailable_RedirectWithUnavailableJson_DoesNotRetry()
    {
        const string jsonErrorBody = "{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\",\"message\":\"retry me\"}}";
        const string targetUrl = "https://origin-b.example/redirected";
        using var scope = CreateChannelScope(_ => CreateRedirectResponse(302, targetUrl, jsonErrorBody, "application/json"));

        var callInvoker = scope.Channel.CreateCallInvoker();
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

        AssertGenericRedirectException(ex, 302, targetUrl, jsonErrorBody);
        Assert.DoesNotContain("retry me", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(scope.Handler.Requests);
    }

    [Fact]
    public async Task ReadResponseAsync_RedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var scope = CreateChannelScope(_ => new HttpResponseMessage(HttpStatusCode.Found) { Content = null });

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
        Assert.Equal(StatusCode.Unknown, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task ReadResponseAsync_NonRedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var scope = CreateChannelScope(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = null });

        var call = scope.Channel.CreateCallInvoker().AsyncUnaryCall(s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
        Assert.Equal(StatusCode.Unavailable, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task ServerStreaming_RedirectWithNullContent_ThrowsRpcExceptionNotNullReference()
    {
        using var scope = CreateChannelScope(_ => new HttpResponseMessage(HttpStatusCode.Found) { Content = null });

        using var call = scope.Channel.CreateCallInvoker().AsyncServerStreamingCall(
            s_serverStreamingMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
    }

    [Fact]
    public async Task ServerStreaming_RedirectWithUnreadableContent_ShortCircuitsWithoutReadingBody()
    {
        var content = new UnreadableHttpContent();
        using var scope = CreateChannelScope(_ => new HttpResponseMessage(HttpStatusCode.Found) { Content = content });

        using var call = scope.Channel.CreateCallInvoker().AsyncServerStreamingCall(
            s_serverStreamingMethod, host: null, default, new SimpleRequest { Name = "item1" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));

        Assert.Equal(StatusCode.Unknown, ex.StatusCode);
        Assert.Equal("Unexpected HTTP status code 302.", ex.Status.Detail);
        Assert.Equal(StatusCode.Unknown, call.GetStatus().StatusCode);
        Assert.True(content.IsDisposed);
    }

    [Fact]
    public async Task CustomHttpClient_IsUsedByRestChannel()
    {
        using var scope = CreateChannelScope(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"name\":\"custom-ok\"}", Encoding.UTF8, "application/json")
        });

        var response = await scope.Channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" }).ResponseAsync;

        Assert.Equal("custom-ok", response.Name);
        Assert.Single(scope.Handler.Requests);
    }

    [Theory]
    [InlineData("origin-a.example", true, "https://origin-a.example/")]
    [InlineData("origin-a.example:8443", true, "https://origin-a.example:8443/")]
    [InlineData("origin-a.example", false, "http://origin-a.example/")]
    [InlineData("[::1]:8080", true, "https://[::1]:8080/")]
    [InlineData("[::1]:8080", false, "http://[::1]:8080/")]
    [InlineData("https://origin-a.example", false, "https://origin-a.example/")]
    [InlineData("HTTPS://origin-a.example", true, "https://origin-a.example/")]
    [InlineData("HTTP://origin-a.example", false, "http://origin-a.example/")]
    public void Constructor_ValidEndpoint_ResolvesExpectedBaseAddress(string endpoint, bool isSecure, string expectedBaseAddress)
    {
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var credentials = isSecure ? ChannelCredentials.SecureSsl : ChannelCredentials.Insecure;
        var channel = new RestChannel(serviceCollection, endpoint, credentials, GrpcChannelOptions.Empty);

        Assert.Equal(new Uri(expectedBaseAddress), channel.BaseAddress);
    }

    [Theory]
    [InlineData("http://origin-a.example")]
    [InlineData("HTTP://origin-a.example")]
    public void Constructor_HttpEndpointWithSecureCredentials_ThrowsInvalidOperationException(string endpoint)
    {
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        Assert.Throws<InvalidOperationException>(() =>
            new RestChannel(serviceCollection, endpoint, ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty));

        var composite = ChannelCredentials.Create(
            ChannelCredentials.SecureSsl,
            CallCredentials.FromInterceptor((_, _) => Task.CompletedTask));
        Assert.Throws<InvalidOperationException>(() =>
            new RestChannel(serviceCollection, endpoint, composite, GrpcChannelOptions.Empty));
    }

    [Fact]
    public void ClientBuilderBase_ApiKeyWithRestAdapter_EnforcesHttps()
    {
        var serviceMetadata = TestServiceMetadata.TestService.WithTransports(ApiTransports.Rest);

        var httpBuilder = new ApiKeyTestClientBuilder(serviceMetadata)
        {
            GrpcAdapter = RestGrpcAdapter.Default,
            ApiKey = "test-api-key",
            Endpoint = "http://origin-a.example"
        };
        Assert.Throws<InvalidOperationException>(() => httpBuilder.Build());

        var bareBuilder = new ApiKeyTestClientBuilder(serviceMetadata)
        {
            GrpcAdapter = RestGrpcAdapter.Default,
            ApiKey = "test-api-key",
            Endpoint = "origin-a.example"
        };
        Assert.IsType<RestCallInvoker>(bareBuilder.Build());
        var channel = Assert.IsType<RestChannel>(bareBuilder.TestLastCreatedChannel);
        Assert.Equal(new Uri("https://origin-a.example/"), channel.BaseAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://origin-a.example")]
    [InlineData("//origin-b.example")]
    [InlineData("/v1/path")]
    [InlineData("https://user:pass@origin-a.example")]
    [InlineData("https://origin-a.example:0")]
    [InlineData("https://origin-a.example?id=session-1")]
    [InlineData("https://origin-a.example#frag")]
    public void Constructor_InvalidEndpoint_ThrowsRedactedArgumentException(string endpoint)
    {
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        var ex = Assert.Throws<ArgumentException>(() =>
            new RestChannel(serviceCollection, endpoint, ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty));

        Assert.Equal("endpoint", ex.ParamName);
        string text = ex.ToString();
        Assert.DoesNotContain("user:pass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("session-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("#frag", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_CustomHttpClient_ValidatesNullInvalidAndOriginMismatch()
    {
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));

        using var nullBaseClient = new HttpClient(handler, disposeHandler: false);
        var nullEx = Assert.Throws<ArgumentException>(() =>
            new RestChannel(serviceCollection, "origin-a.example", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, nullBaseClient));
        Assert.Equal("httpClient", nullEx.ParamName);

        using var ftpBaseClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("ftp://origin-a.example/") };
        var ftpEx = Assert.Throws<ArgumentException>(() =>
            new RestChannel(serviceCollection, "origin-a.example", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, ftpBaseClient));
        Assert.Equal("httpClient", ftpEx.ParamName);

        using var httpBaseClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://origin-a.example/") };
        Assert.Throws<InvalidOperationException>(() =>
            new RestChannel(serviceCollection, "origin-a.example", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, httpBaseClient));

        using var otherOriginClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://origin-b.example/") };
        Assert.Throws<InvalidOperationException>(() =>
            new RestChannel(serviceCollection, "origin-a.example", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, otherOriginClient));
    }

    [Fact]
    public async Task AuthInterceptor_ReceivesOriginWithoutBaseAddressPath()
    {
        string capturedServiceUrl = null;
        var credentials = ChannelCredentials.Create(
            ChannelCredentials.SecureSsl,
            CallCredentials.FromInterceptor((context, metadata) =>
            {
                capturedServiceUrl = context.ServiceUrl;
                metadata.Add("authorization", "Bearer interceptor-token");
                return Task.CompletedTask;
            }));

        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"name\":\"ok\"}", Encoding.UTF8, "application/json")
        });
        var expectedBaseAddress = new Uri("https://origin-a.example/prefix/");
        using var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = expectedBaseAddress };

        var channel = new RestChannel(serviceCollection, "origin-a.example", credentials, GrpcChannelOptions.Empty, httpClient);
        Assert.Equal(expectedBaseAddress, channel.BaseAddress);

        var response = await channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" }).ResponseAsync;

        Assert.Equal("ok", response.Name);
        Assert.Equal("https://origin-a.example", capturedServiceUrl);
    }

    private sealed class ApiKeyTestClientBuilder : ClientBuilderBase<CallInvoker>
    {
        public ApiKeyTestClientBuilder(ServiceMetadata serviceMetadata) : base(serviceMetadata) { }

        public ChannelBase TestLastCreatedChannel => LastCreatedChannel;

        public override CallInvoker Build()
        {
            Validate();
            return CreateCallInvoker();
        }

        public override async Task<CallInvoker> BuildAsync(CancellationToken cancellationToken = default)
        {
            Validate();
            return await CreateCallInvokerAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override ChannelPool GetChannelPool() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("other.example")]
    [InlineData("origin-a.example")]
    [InlineData("")]
    [InlineData("[::1]:8443")]
    public void PerCallHostOverride_ThrowsSynchronouslyWithoutAuthOrHttp(string host)
    {
        int authCalls = 0;
        var credentials = ChannelCredentials.Create(
            ChannelCredentials.SecureSsl,
            CallCredentials.FromInterceptor((_, metadata) =>
            {
                authCalls++;
                metadata.Add("authorization", "Bearer interceptor-token");
                return Task.CompletedTask;
            }));

        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://origin-a.example/") };

        var channel = new RestChannel(serviceCollection, "origin-a.example", credentials, GrpcChannelOptions.Empty, httpClient);
        var invoker = channel.CreateCallInvoker();
        var request = new SimpleRequest { Name = "item1" };

        Assert.Throws<NotSupportedException>(() => invoker.AsyncUnaryCall(s_unaryGetMethod, host, default, request));
        Assert.Throws<NotSupportedException>(() => invoker.AsyncServerStreamingCall(s_serverStreamingMethod, host, default, request));
        Assert.Throws<NotSupportedException>(() => invoker.BlockingUnaryCall(s_unaryGetMethod, host, default, request));

        Assert.Equal(0, authCalls);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://origin-b.example/upload?upload_id=private123")]
    [InlineData("http://origin-a.example/upload?upload_id=private123")]
    [InlineData("ftp://origin-a.example/upload?upload_id=private123")]
    [InlineData("https://user:pass@origin-a.example/upload?upload_id=private123")]
    public async Task SendAsync_InvalidOrCrossOriginRequestUri_ThrowsRedactedWithoutAuthOrHttp(string requestUriString)
    {
        int authCalls = 0;
        var credentials = ChannelCredentials.Create(
            ChannelCredentials.SecureSsl,
            CallCredentials.FromInterceptor((_, metadata) =>
            {
                authCalls++;
                metadata.Add("authorization", "Bearer interceptor-token");
                return Task.CompletedTask;
            }));

        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://origin-a.example/") };

        var channel = new RestChannel(serviceCollection, "origin-a.example", credentials, GrpcChannelOptions.Empty, httpClient);
        var client = new ResumableUploadClient<SimpleRequest, SimpleResponse>((RestCallInvoker) channel.CreateCallInvoker(), s_resumableUploadMethod);
        var uploadRequest = new ResumableUploadRequest(new Uri(requestUriString, UriKind.Absolute));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.QueryOffsetAsync(uploadRequest, CreateCallOptionsWithHeaders()).ResponseAsync);

        string text = ex.ToString();
        Assert.DoesNotContain("user:pass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("private123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/upload", text, StringComparison.Ordinal);
        Assert.Equal(0, authCalls);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SendAsync_PostConstructionHttpClientBaseAddressMutation_UsesImmutableChannelBaseAddress()
    {
        string capturedServiceUrl = null;
        var credentials = ChannelCredentials.Create(
            ChannelCredentials.SecureSsl,
            CallCredentials.FromInterceptor((context, metadata) =>
            {
                capturedServiceUrl = context.ServiceUrl;
                metadata.Add("authorization", "Bearer interceptor-token");
                return Task.CompletedTask;
            }));

        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"name\":\"ok\"}", Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://origin-a.example/") };

        var channel = new RestChannel(serviceCollection, "origin-a.example", credentials, GrpcChannelOptions.Empty, httpClient);
        httpClient.BaseAddress = new Uri("https://origin-b.example/");

        var response = await channel.CreateCallInvoker().AsyncUnaryCall(
            s_unaryGetMethod, host: null, default, new SimpleRequest { Name = "item1" }).ResponseAsync;

        Assert.Equal("ok", response.Name);
        Assert.Equal("https://origin-a.example", capturedServiceUrl);
        var recorded = Assert.Single(handler.Requests);
        Assert.Equal(new Uri("https://origin-a.example/v1/item1"), recorded.RequestUri);
    }

    [Fact]
    public async Task SendAsync_LoopbackAlias_AllowedForPlaintextHttpAndRejectedForHttps()
    {
        using var httpScope = CreateChannelScope(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"name\":\"ok\"}", Encoding.UTF8, "application/json")
            };
            response.Headers.TryAddWithoutValidation(ResumableUploadClient.SizeReceivedHeaderName, "0");
            response.Headers.TryAddWithoutValidation(ResumableUploadClient.StatusHeaderName, ResumableUploadClient.ActiveStatusValue);
            return response;
        }, "http://localhost:8080/");

        var httpClient = new ResumableUploadClient<SimpleRequest, SimpleResponse>(
            (RestCallInvoker) httpScope.Channel.CreateCallInvoker(), s_resumableUploadMethod);
        var uploadResponse = await httpClient.QueryOffsetAsync(
            new ResumableUploadRequest(new Uri("http://127.0.0.1:8080/upload"))).ResponseAsync;
        Assert.Equal(0, uploadResponse.CommittedOffset);
        var recorded = Assert.Single(httpScope.Handler.Requests);
        Assert.Equal(new Uri("http://127.0.0.1:8080/upload"), recorded.RequestUri);

        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var httpsHandler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpsHttpClient = new HttpClient(httpsHandler, disposeHandler: false) { BaseAddress = new Uri("https://localhost:8443/") };
        var httpsChannel = new RestChannel(serviceCollection, "https://localhost:8443", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, httpsHttpClient);
        var httpsClient = new ResumableUploadClient<SimpleRequest, SimpleResponse>(
            (RestCallInvoker) httpsChannel.CreateCallInvoker(), s_resumableUploadMethod);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            httpsClient.QueryOffsetAsync(new ResumableUploadRequest(new Uri("https://127.0.0.1:8443/upload"))).ResponseAsync);
        Assert.Empty(httpsHandler.Requests);
    }

    [Fact]
    public async Task ApiCall_WithRetry_CrossOriginRequestUri_DoesNotRetry()
    {
        var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
        using var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://origin-a.example/") };

        var channel = new RestChannel(serviceCollection, "origin-a.example", ChannelCredentials.SecureSsl, GrpcChannelOptions.Empty, httpClient);
        var callInvoker = channel.CreateCallInvoker();
        var startedMethod = new Method<ResumableUploadRequest, SimpleResponse>(
            MethodType.Unary,
            ResumableUploadServiceFullName,
            "UploadMedia#started",
            Marshallers.Create<ResumableUploadRequest>(_ => Array.Empty<byte>(), _ => throw new NotSupportedException()),
            s_responseMarshaller);

        var retrySettings = new RetrySettings(
            maxAttempts: 3,
            initialBackoff: TimeSpan.FromMilliseconds(1),
            maxBackoff: TimeSpan.FromMilliseconds(5),
            backoffMultiplier: 1.0,
            retryFilter: RetrySettings.FilterForStatusCodes(StatusCode.Unknown, StatusCode.Unavailable),
            backoffJitter: RetrySettings.NoJitter);
        int delegateAttempts = 0;
        var apiCall = ApiCall.Create(
            startedMethod.Name,
            (ResumableUploadRequest req, CallOptions opts) =>
            {
                delegateAttempts++;
                return callInvoker.AsyncUnaryCall(startedMethod, host: null, opts, req);
            },
            (ResumableUploadRequest req, CallOptions opts) =>
            {
                delegateAttempts++;
                return callInvoker.BlockingUnaryCall(startedMethod, host: null, opts, req);
            },
            CallSettings.FromRetry(retrySettings),
            SystemClock.Instance)
            .WithRetry(SystemClock.Instance, SystemScheduler.Instance, NullLogger.Instance);

        var request = new ResumableUploadRequest(new Uri("https://origin-b.example/upload?upload_id=private123"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => apiCall.Async(request, null));

        Assert.DoesNotContain("private123", ex.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, delegateAttempts);
        Assert.Empty(handler.Requests);
    }

    private sealed class RestChannelScope : IDisposable
    {
        public RecordingHttpMessageHandler Handler { get; }
        public HttpClient HttpClient { get; }
        public RestChannel Channel { get; }

        public RestChannelScope(Func<RecordedHttpRequest, HttpResponseMessage> responseFactory, string endpoint)
        {
            var baseAddress = new Uri(endpoint);
            Handler = new RecordingHttpMessageHandler(responseFactory);
            HttpClient = new HttpClient(Handler, disposeHandler: false);
            HttpClient.BaseAddress = baseAddress;
            var serviceCollection = RestServiceCollection.Create(s_apiMetadata);
            Channel = new RestChannel(serviceCollection, endpoint, ChannelCredentials.Insecure, GrpcChannelOptions.Empty, HttpClient);
        }

        public void Dispose()
        {
            HttpClient.Dispose();
            Handler.Dispose();
        }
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
}
