/*
 * Copyright 2022 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using Xunit;
using GC = Grpc.Core;

namespace Google.Api.Gax.Grpc.Rest.Tests
{
    public class ReadHttpResponseMessageTest
    {
        private static readonly Status s_sampleStatus = new Status
        {
            Code = (int) GC::StatusCode.AlreadyExists,
            Message = "Some message",
            Details = { Any.Pack(new ErrorInfo { Domain = "googleapis.com", Metadata = { { "x", "y" } }, Reason = "It failed" }) }
        };

        private static readonly string s_sampleJson = @"
{
  'error': {
    'message': 'Some message',
    'status': 'ALREADY_EXISTS',
    'details': [{
      '@type': 'type.googleapis.com/google.rpc.ErrorInfo',
      'domain': 'googleapis.com',
      'reason': 'It failed',
      'metadata': {
        'x': 'y'
      }
    }]
  }
}".Replace('\'', '"');

        [Fact]
        public void GetTrailers_SuccessResponse()
        {
            var json = new Error
            {
                Error_ = new Error.Types.Status { Message = "Some message", Code = 100 }
            }.ToString();
            var response = CreateResponse(HttpStatusCode.OK, json);
            // No trailers, even though it's valid as an error, because the response was a 200.
            Assert.Empty(response.GetTrailers());
        }

        [Theory]
        [InlineData("")]
        [InlineData("<html>Not found</html>")]
        [InlineData("This is just plain text")]
        [InlineData("{}")] // Valid wrapper, but no error property.
        public void CreateRpcStatus_NonErrorStatusResponse(string text)
        {
            var expectedStatus = new Status
            {
                Code = (int) GC::StatusCode.Internal,
                Message = text
            };
            var actualStatus = ReadHttpResponseMessage.CreateRpcStatus(HttpStatusCode.InternalServerError, text);
            Assert.Equal(expectedStatus, actualStatus);
        }

        [Fact]
        public void CreateRpcStatus_ValidStatus()
        {
            // Note: the NotFound is ignored here, because the Code in the status is used instead.
            var actualStatus = ReadHttpResponseMessage.CreateRpcStatus(HttpStatusCode.NotFound, s_sampleJson);
            Assert.Equal(s_sampleStatus, actualStatus);
        }

        [Fact]
        public void CreateRpcStatus_ArrayStatus()
        {
            // Note: the NotFound is ignored here, because the Code in the status is used instead.
            var actualStatus = ReadHttpResponseMessage.CreateRpcStatus(HttpStatusCode.NotFound, $"[ {s_sampleJson} ]");
            Assert.Equal(s_sampleStatus, actualStatus);
        }

        [Fact]
        public void CreateRpcStatus_NoGrpcStatusCode()
        {
            // This is what some Compute responses look like. There's no gRPC status code,
            // and no details - but the deprecated "errors" field is populated.
            string json = @"
{
  'error': {
    'code': 404,
    'message': 'The resource xyz was not found',
    'errors': [
      {
        'message': 'The resource xyz was not found',
        'domain': 'global',
        'reason': 'notFound'
      }
    ]
  }
}".Replace('\'', '"');
            var actualStatus = ReadHttpResponseMessage.CreateRpcStatus(HttpStatusCode.NotFound, json);
            var expectedStatus = new Status
            {
                Code = (int) GC::StatusCode.NotFound,
                Message = "The resource xyz was not found"
            };
            Assert.Equal(expectedStatus, actualStatus);
        }

        [Fact]
        public void CreateRpcStatus_UnknownAny()
        {
            string json = @"
{
  'error': {
    'message': 'Some message',
    'status': 'ALREADY_EXISTS',
    'details': [{
      '@type': 'type.googleapis.com/google.rpc.ErrorInfo',
      'domain': 'googleapis.com',
      'reason': 'It failed',
      'metadata': {
        'x': 'y'
      }
    }, {
      '@type': 'type.googleapis.com/google.rpc.SnazzyNewMessage',
      'step3': 'profit'
    }, {
      '@type': 'type.googleapis.com/google.rpc.LocalizedMessage',
      'locale': 'en-US',
      'message': 'It failed badly'
    }]
  }
}".Replace('\'', '"');
            var actualStatus = ReadHttpResponseMessage.CreateRpcStatus(HttpStatusCode.PreconditionFailed, json);
            var expectedStatus = new Status
            {
                Code = (int) GC::StatusCode.AlreadyExists,
                Message = "Some message",
                Details =
                {
                    Any.Pack(new ErrorInfo { Domain = "googleapis.com", Reason = "It failed", Metadata = { { "x", "y" } } }),
                    // The middle details are omitted because we can't parse them.
                    Any.Pack(new LocalizedMessage { Locale = "en-US", Message = "It failed badly" })
                }
            };
            Assert.Equal(expectedStatus, actualStatus);
        }

        [Fact]
        public void GetTrailers_WithStatus()
        {
            var response = CreateResponse(HttpStatusCode.NotFound, s_sampleJson);
            var trailer = Assert.Single(response.GetTrailers());
            Assert.Equal(RpcExceptionExtensions.StatusDetailsTrailerName, trailer.Key);
            var actualStatus = Status.Parser.ParseFrom(trailer.ValueBytes);
            Assert.Equal(s_sampleStatus, actualStatus);
        }

        [Theory]
        [InlineData(200, false)]
        [InlineData(299, false)]
        [InlineData(300, true)]
        [InlineData(301, true)]
        [InlineData(302, true)]
        [InlineData(303, true)]
        [InlineData(304, true)]
        [InlineData(307, true)]
        [InlineData(308, true)]
        [InlineData(399, true)]
        [InlineData(400, false)]
        public void IsRedirectStatusCode_ReturnsExpectedResult(int statusCode, bool expected)
        {
            Assert.Equal(expected, ReadHttpResponseMessage.IsRedirectStatusCode((HttpStatusCode) statusCode));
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

            Assert.Equal((int) GC::StatusCode.Unknown, status.Code);
            Assert.Equal($"Unexpected HTTP status code {statusCode}.", status.Message);
            Assert.Empty(status.Details);
        }

        [Fact]
        public void ReadHeaders_UploadUrlEmitsSeparateEntries_OtherMultiValueHeadersJoined()
        {
            using var httpResponse = new HttpResponseMessage(HttpStatusCode.OK);
            httpResponse.Headers.TryAddWithoutValidation(ResumableUploadClient.UploadUrlHeaderName, "https://origin-a.example/upload/one");
            httpResponse.Headers.TryAddWithoutValidation("x-goog-upload-url", "https://origin-b.example/upload/two");
            httpResponse.Headers.TryAddWithoutValidation("x-custom-multi", "value1");
            httpResponse.Headers.TryAddWithoutValidation("x-custom-multi", "value2");

            var metadata = ReadHttpResponseMessage.ReadHeaders(httpResponse.Headers);

            var uploadUrls = metadata
                .Where(e => string.Equals(e.Key, ResumableUploadClient.UploadUrlHeaderName, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value)
                .ToArray();
            Assert.Equal(new[] { "https://origin-a.example/upload/one", "https://origin-b.example/upload/two" }, uploadUrls);

            var customEntry = Assert.Single(metadata, e => string.Equals(e.Key, "x-custom-multi", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("value1;value2", customEntry.Value);
        }

        private static ReadHttpResponseMessage CreateResponse(HttpStatusCode statusCode, string content) =>
            new ReadHttpResponseMessage(new HttpResponseMessage
            {
                StatusCode = statusCode,
                Content = new StringContent(content),
            }, content);
    }
}
