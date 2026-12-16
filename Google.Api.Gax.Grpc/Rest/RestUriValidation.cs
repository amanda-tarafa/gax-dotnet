/*
 * Copyright 2026 Google LLC
 * Use of this source code is governed by a BSD-style
 * license that can be found in the LICENSE file or at
 * https://developers.google.com/open-source/licenses/bsd
 */

using Google.Apis.Util;
using System;

namespace Google.Api.Gax.Grpc.Rest
{
    /// <summary>
    /// Helpers for validating outgoing REST request URIs and channel target origins.
    /// </summary>
    internal static class RestUriValidation
    {
        private static bool IsHttpScheme(Uri uri) =>
            uri is not null && uri.IsAbsoluteUri && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        private static bool IsHttpsScheme(Uri uri) =>
            uri is not null && uri.IsAbsoluteUri && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        private static bool IsLoopbackHost(string idnHost) =>
            string.Equals(idnHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(idnHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(idnHost, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(idnHost, "[::1]", StringComparison.OrdinalIgnoreCase);

        internal static bool AreEquivalentOrigin(Uri expected, Uri actual) =>
            UriUtilities.AreSameOrigin(expected, actual) ||
            (IsHttpScheme(expected) &&
             IsHttpScheme(actual) &&
             expected.Port > 0 &&
             expected.Port == actual.Port &&
             IsLoopbackHost(expected.IdnHost) &&
             IsLoopbackHost(actual.IdnHost));

        internal static void ValidateChannelTargetUri(Uri targetUri, Uri channelBaseAddress, bool channelIsSecure, bool isArgument, string paramName = null)
        {
            if (targetUri is null ||
                !UriUtilities.IsHttpOrHttpsScheme(targetUri) ||
                string.IsNullOrEmpty(targetUri.Host) ||
                targetUri.Port <= 0 ||
                !string.IsNullOrEmpty(targetUri.UserInfo))
            {
                throw CreateTargetException(
                    "Target URI must be a non-null absolute HTTP or HTTPS URI without user info.",
                    isArgument,
                    paramName);
            }

            if ((channelIsSecure || (channelBaseAddress is not null && IsHttpsScheme(channelBaseAddress))) && !IsHttpsScheme(targetUri))
            {
                throw CreateTargetException(
                    $"Target URI scheme '{targetUri.Scheme}' is not allowed for a secure channel.",
                    isArgument,
                    paramName);
            }

            if (channelBaseAddress is not null && !AreEquivalentOrigin(channelBaseAddress, targetUri))
            {
                throw CreateTargetException(
                    $"Target URI origin '{UriUtilities.FormatOrigin(targetUri)}' does not match channel origin '{UriUtilities.FormatOrigin(channelBaseAddress)}'.",
                    isArgument,
                    paramName);
            }
        }

        internal static Uri ResolveAndValidateRequestUri(Uri requestUri, Uri channelBaseAddress, bool channelIsSecure)
        {
            GaxPreconditions.CheckNotNull(channelBaseAddress, nameof(channelBaseAddress));
            if (requestUri is null)
            {
                throw new InvalidOperationException("Request URI cannot be null.");
            }

            if (requestUri.IsAbsoluteUri)
            {
                ValidateChannelTargetUri(requestUri, channelBaseAddress, channelIsSecure, isArgument: false);
                return requestUri;
            }

            string originalString = requestUri.OriginalString;
            if (originalString.TrimStart().StartsWith("//", StringComparison.Ordinal) || originalString.IndexOf('\\') >= 0)
            {
                throw new InvalidOperationException("Relative request URI cannot be protocol-relative or contain backslashes.");
            }
            if (!Uri.TryCreate(channelBaseAddress, requestUri, out Uri effectiveUri))
            {
                throw new InvalidOperationException("Relative request URI could not be resolved against the channel base address.");
            }

            ValidateChannelTargetUri(effectiveUri, channelBaseAddress, channelIsSecure, isArgument: false);
            return effectiveUri;
        }

        internal static Uri ParseStartUploadUri(string rawUploadUrl, Uri channelBaseAddress = null, bool channelIsSecure = false)
        {
            if (string.IsNullOrEmpty(rawUploadUrl) ||
                !Uri.TryCreate(rawUploadUrl, UriKind.Absolute, out Uri uploadUri))
            {
                throw new InvalidOperationException("The upload session response did not contain a valid upload URI.");
            }

            ValidateChannelTargetUri(uploadUri, channelBaseAddress, channelIsSecure, isArgument: false);
            return uploadUri;
        }

        private static Exception CreateTargetException(string message, bool isArgument, string paramName) =>
            isArgument ? new ArgumentException(message, paramName) : new InvalidOperationException(message);
    }
}
