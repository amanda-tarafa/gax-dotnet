/*
 * Copyright 2026 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Google.Api.Gax.Tests;

public class GkePlatformDetailsRedirectTest
{
    [Fact]
    public void CreateKubernetesHttpClientHandler_DisablesAutoRedirect()
    {
        using var cert = CreateTestCertificate();
        using var handler = GkePlatformDetails.CreateKubernetesHttpClientHandler(cert);

        if (handler.SupportsRedirectConfiguration)
        {
            Assert.False(handler.AllowAutoRedirect);
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task CreateKubernetesHttpClientHandler_DoesNotFollowRedirect(int statusCode)
    {
        using var originB = new LoopbackHttpServer(_ => new HttpResponseSpec(200, "{}"));
        using var originA = new LoopbackHttpServer(_ => new HttpResponseSpec(
            statusCode,
            "<html><body>Redirect</body></html>",
            new Dictionary<string, string> { { "Location", $"{originB.BaseUri}api/v1/namespaces/default" } }));

        using var cert = CreateTestCertificate();
        using var handler = GkePlatformDetails.CreateKubernetesHttpClientHandler(cert);
        using var client = new HttpClient(handler, disposeHandler: false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-k8s-token");

        using var response = await client.GetAsync($"{originA.BaseUri}api/v1/namespaces/default");

        Assert.Equal(statusCode, (int) response.StatusCode);
        var originARequest = Assert.Single(originA.Requests);
        Assert.Equal("Bearer test-k8s-token", originARequest.Headers["Authorization"]);
        Assert.Empty(originB.Requests);
    }

    private static X509Certificate2 CreateTestCertificate()
    {
#if NET8_0_OR_GREATER
        using var ecdsa = ECDsa.Create();
        var request = new CertificateRequest("CN=gax-redirect-test", ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
#else
        return null;
#endif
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
