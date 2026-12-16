/*
 * Copyright 2026 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using System;
using Xunit;

namespace Google.Api.Gax.Grpc.Rest.Tests;

public class RestUriValidationTest
{
    [Theory]
    [InlineData("https://origin-a.example/", "HTTPS://ORIGIN-A.EXAMPLE:443/v1", true)]
    [InlineData("http://origin-a.example/", "http://origin-a.example:80/v1", true)]
    [InlineData("http://localhost:8080/", "http://127.0.0.1:8080/upload", true)]
    [InlineData("http://localhost:8080/", "http://[::1]:8080/upload", true)]
    [InlineData("http://127.0.0.1:8080/", "http://[::1]:8080/upload", true)]
    [InlineData("http://localhost:8080/", "http://127.0.0.1:8081/upload", false)]
    [InlineData("https://localhost:8443/", "https://127.0.0.1:8443/upload", false)]
    [InlineData("https://localhost:8443/", "https://[::1]:8443/upload", false)]
    [InlineData("https://origin-a.example/", "https://origin-b.example/upload", false)]
    public void AreEquivalentOrigin_HandlesSameOriginAndPlaintextLoopbackAliases(
        string expectedUri, string actualUri, bool expectedResult)
    {
        var expected = new Uri(expectedUri, UriKind.Absolute);
        var actual = new Uri(actualUri, UriKind.Absolute);
        Assert.Equal(expectedResult, RestUriValidation.AreEquivalentOrigin(expected, actual));
    }

    [Fact]
    public void ValidateChannelTargetUri_InvalidStructure_ThrowsExpectedExceptionType()
    {
        var baseAddress = new Uri("https://origin-a.example/");

        Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ValidateChannelTargetUri(null, baseAddress, channelIsSecure: true, isArgument: false));
        var nullArgEx = Assert.Throws<ArgumentException>(() =>
            RestUriValidation.ValidateChannelTargetUri(null, baseAddress, channelIsSecure: true, isArgument: true, paramName: "uploadUri"));
        Assert.Equal("uploadUri", nullArgEx.ParamName);

        foreach (var invalid in new[]
        {
            new Uri("/upload?upload_id=private123", UriKind.Relative),
            new Uri("ftp://origin-a.example/upload?upload_id=private123", UriKind.Absolute),
            new Uri("https://user:pass@origin-a.example/upload?upload_id=private123", UriKind.Absolute)
        })
        {
            var opEx = Assert.Throws<InvalidOperationException>(() =>
                RestUriValidation.ValidateChannelTargetUri(invalid, baseAddress, channelIsSecure: true, isArgument: false));
            Assert.DoesNotContain("user:pass", opEx.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("private123", opEx.ToString(), StringComparison.Ordinal);

            var argEx = Assert.Throws<ArgumentException>(() =>
                RestUriValidation.ValidateChannelTargetUri(invalid, baseAddress, channelIsSecure: true, isArgument: true, paramName: "uploadUri"));
            Assert.Equal("uploadUri", argEx.ParamName);
            Assert.DoesNotContain("user:pass", argEx.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("private123", argEx.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateChannelTargetUri_SecureChannel_EnforcesHttpsWithOrWithoutBaseAddress()
    {
        var httpsTarget = new Uri("https://origin-a.example/upload?upload_id=private123");
        var httpTarget = new Uri("http://origin-a.example/upload?upload_id=private123");

        RestUriValidation.ValidateChannelTargetUri(httpsTarget, channelBaseAddress: null, channelIsSecure: true, isArgument: false);
        Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ValidateChannelTargetUri(httpTarget, channelBaseAddress: null, channelIsSecure: true, isArgument: false));

        var argEx = Assert.Throws<ArgumentException>(() =>
            RestUriValidation.ValidateChannelTargetUri(httpTarget, channelBaseAddress: null, channelIsSecure: true, isArgument: true, paramName: "uploadUri"));
        Assert.Equal("uploadUri", argEx.ParamName);

        var httpsBase = new Uri("https://origin-a.example/");
        Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ValidateChannelTargetUri(httpTarget, httpsBase, channelIsSecure: false, isArgument: false));
    }

    [Fact]
    public void ValidateChannelTargetUri_CrossOrigin_ThrowsRedactedOriginMessage()
    {
        var baseAddress = new Uri("https://origin-a.example/");
        var target = new Uri("https://origin-b.example/upload?upload_id=private123");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ValidateChannelTargetUri(target, baseAddress, channelIsSecure: true, isArgument: false));

        Assert.Contains("https://origin-b.example", ex.Message, StringComparison.Ordinal);
        Assert.Contains("https://origin-a.example", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private123", ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/upload", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAndValidateRequestUri_NullRequestUri_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ResolveAndValidateRequestUri(null, new Uri("https://origin-a.example/"), channelIsSecure: true));
    }

    [Theory]
    [InlineData("v1/items?upload_id=private123", UriKind.Relative, "https://origin-a.example/", true, "https://origin-a.example/v1/items?upload_id=private123")]
    [InlineData("/v1/items", UriKind.Relative, "https://origin-a.example/prefix/", true, "https://origin-a.example/v1/items")]
    [InlineData("https://origin-a.example/upload?upload_id=private123", UriKind.Absolute, "https://origin-a.example/", true, "https://origin-a.example/upload?upload_id=private123")]
    [InlineData("http://127.0.0.1:8080/upload", UriKind.Absolute, "http://localhost:8080/", false, "http://127.0.0.1:8080/upload")]
    public void ResolveAndValidateRequestUri_ValidUris_ReturnsResolvedUri(
        string requestUriString, UriKind uriKind, string baseAddressString, bool isSecure, string expectedResolved)
    {
        var requestUri = new Uri(requestUriString, uriKind);
        var baseAddress = new Uri(baseAddressString, UriKind.Absolute);

        var resolved = RestUriValidation.ResolveAndValidateRequestUri(requestUri, baseAddress, isSecure);
        Assert.Equal(new Uri(expectedResolved, UriKind.Absolute), resolved);
    }

    [Theory]
    [InlineData("//origin-b.example/v1", UriKind.Relative)]
    [InlineData(" //origin-a.example/v1", UriKind.Relative)]
    [InlineData("v1/foo\\bar", UriKind.Relative)]
    [InlineData("https://origin-b.example/upload?upload_id=private123", UriKind.Absolute)]
    [InlineData("http://origin-a.example/upload?upload_id=private123", UriKind.Absolute)]
    [InlineData("https://user:pass@origin-a.example/v1?upload_id=private123", UriKind.Absolute)]
    public void ResolveAndValidateRequestUri_InvalidUris_ThrowsRedactedInvalidOperationException(string requestUriString, UriKind uriKind)
    {
        var requestUri = new Uri(requestUriString, uriKind);
        var baseAddress = new Uri("https://origin-a.example/", UriKind.Absolute);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ResolveAndValidateRequestUri(requestUri, baseAddress, channelIsSecure: true));
        string text = ex.ToString();
        Assert.DoesNotContain("user:pass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("private123", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStartUploadUri_ValidUris_ReturnsUploadUri()
    {
        var httpsUri = RestUriValidation.ParseStartUploadUri(
            "https://origin-a.example/upload?upload_id=private123",
            new Uri("https://origin-a.example/"),
            channelIsSecure: true);
        Assert.Equal(new Uri("https://origin-a.example/upload?upload_id=private123"), httpsUri);

        var httpLoopback = RestUriValidation.ParseStartUploadUri(
            "http://127.0.0.1:8080/upload?id=session-1",
            new Uri("http://localhost:8080/"),
            channelIsSecure: false);
        Assert.Equal(new Uri("http://127.0.0.1:8080/upload?id=session-1"), httpLoopback);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/upload/session")]
    [InlineData("//origin-b.example/upload")]
    [InlineData("ftp://origin-a.example/upload")]
    [InlineData("https://user:pass@origin-a.example/upload?id=session-1")]
    [InlineData("http://origin-a.example/upload?upload_id=private123")]
    public void ParseStartUploadUri_InvalidOrHttpOnHttps_ThrowsRedactedInvalidOperationException(string rawUploadUrl)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ParseStartUploadUri(rawUploadUrl, new Uri("https://origin-a.example/"), channelIsSecure: true));
        string text = ex.ToString();
        Assert.DoesNotContain("user:pass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("session-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("private123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/upload", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStartUploadUri_NullBaseAddressWithSecureChannel_EnforcesHttps()
    {
        var httpsUri = RestUriValidation.ParseStartUploadUri(
            "https://origin-a.example/upload?upload_id=private123",
            channelBaseAddress: null,
            channelIsSecure: true);
        Assert.Equal(new Uri("https://origin-a.example/upload?upload_id=private123"), httpsUri);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ParseStartUploadUri(
                "http://origin-a.example/upload?upload_id=private123",
                channelBaseAddress: null,
                channelIsSecure: true));
        Assert.DoesNotContain("private123", ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/upload", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStartUploadUri_CrossOrigin_ThrowsRedactedOriginMessage()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RestUriValidation.ParseStartUploadUri(
                "https://origin-b.example/upload?upload_id=private123",
                new Uri("https://origin-a.example/"),
                channelIsSecure: true));

        Assert.Contains("https://origin-b.example", ex.Message, StringComparison.Ordinal);
        Assert.Contains("https://origin-a.example", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private123", ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/upload", ex.ToString(), StringComparison.Ordinal);
    }
}
