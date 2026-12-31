// <copyright file="HttpRequest.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

using System.Text;
using System.Text.RegularExpressions;
using PinchHitter.Internal;

/// <summary>
/// Represents the data of an HTTP request.
/// </summary>
public class HttpRequest
{
    private static readonly Regex NavigationLineRegex = new(@"(.*)\s+(.*)\s+(.*)");
    private readonly string requestId = Guid.NewGuid().ToString();
    private readonly Dictionary<string, List<string>> headers = new(StringComparer.OrdinalIgnoreCase);
    private HttpRequestMethod method = HttpRequestMethod.Get;
    private Uri? uri;
    private string httpVersion = string.Empty;
    private string body = string.Empty;
    private ReadOnlyMemory<byte> bodyBytes = ReadOnlyMemory<byte>.Empty;

    private HttpRequest()
    {
    }

    /// <summary>
    /// Gets the unique identifier of this HTTP request.
    /// </summary>
    public string Id => this.requestId;

    /// <summary>
    /// Gets the method of this HTTP request.
    /// </summary>
    public HttpRequestMethod Method => this.method;

    /// <summary>
    /// Gets the URI of this HTTP request.
    /// </summary>
    public Uri? Uri => this.uri;

    /// <summary>
    /// Gets the HTTP version of this HTTP request.
    /// </summary>
    public string HttpVersion => this.httpVersion;

    /// <summary>
    /// Gets the list of headers for this HTTP request.
    /// </summary>
    public Dictionary<string, List<string>> Headers => this.headers;

    /// <summary>
    /// Gets the body of this HTTP request as text.
    /// </summary>
    /// <remarks>
    /// The body is decoded as UTF-8, and its line breaks are normalized. Each carriage return and line feed
    /// pair (<c>\r\n</c>) becomes a single line feed (<c>\n</c>), and any such pairs at the start of the body
    /// are omitted. Use <see cref="BodyBytes"/> for the exact content, or if the body is not text.
    /// </remarks>
    public string Body => this.body;

    /// <summary>
    /// Gets the exact content of the body of this HTTP request, as an array of bytes.
    /// </summary>
    /// <remarks>
    /// If the client sent the body in chunks, this is the content of those chunks.
    /// </remarks>
    public ReadOnlyMemory<byte> BodyBytes => this.bodyBytes;

    /// <summary>
    /// Gets a value indicating whether this HTTP request is a WebSocket handshake request.
    /// </summary>
    public bool IsWebSocketHandshakeRequest
    {
        get
        {
            return this.headers.HasToken("Connection", "Upgrade") && this.headers.HasToken("Upgrade", "websocket") &&
                this.headers.ContainsKey("Sec-WebSocket-Key") && this.headers["Sec-WebSocket-Key"].Count > 0;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the client asked to close the connection after the response to this HTTP request.
    /// </summary>
    internal bool IsConnectionCloseRequested => !this.IsWebSocketHandshakeRequest && this.headers.HasToken("Connection", "close");

    /// <summary>
    /// Parses an incoming HTTP request received over a connection that is not secured with SSL/TLS.
    /// </summary>
    /// <param name="rawRequest">The string containing the HTTP request.</param>
    /// <param name="parsedRequest">The parsed HTTP request.</param>
    /// <returns><see langword="true"/> if the HTTP request was successfully parsed; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string rawRequest, out HttpRequest parsedRequest) => TryParse(Encoding.UTF8.GetBytes(rawRequest), false, out parsedRequest);

    /// <summary>
    /// Parses an incoming HTTP request.
    /// </summary>
    /// <param name="requestData">The data of the HTTP request, with a body that is not in chunks.</param>
    /// <param name="isSecure">A value indicating whether the request was received over a connection secured with SSL/TLS, which determines the scheme of its URI.</param>
    /// <param name="parsedRequest">The parsed HTTP request.</param>
    /// <returns><see langword="true"/> if the HTTP request was successfully parsed; otherwise <see langword="false"/>.</returns>
    internal static bool TryParse(byte[] requestData, bool isSecure, out HttpRequest parsedRequest)
    {
        HttpRequest result = new();
        string[] requestLines = Encoding.UTF8.GetString(requestData).Split(new string[] { "\r\n" }, StringSplitOptions.None);
        int currentLine = 0;

        string navigationLine = requestLines[currentLine];
        if (!NavigationLineRegex.IsMatch(navigationLine))
        {
            parsedRequest = result;
            return false;
        }

        Match match = NavigationLineRegex.Match(navigationLine);
        string method = match.Groups[1].Value;
        string relativeUrl = match.Groups[2].Value;
        result.httpVersion = match.Groups[3].Value;

        // The response to a request depends on its method, even if the rest of the request is invalid.
        bool isMethodValid = Enum.TryParse<HttpRequestMethod>(method, true, out result.method);

        currentLine++;

        while (currentLine < requestLines.Length && requestLines[currentLine].Length > 0)
        {
            string rawHeader = requestLines[currentLine];
            string[] readerInfo = rawHeader.Split(new string[] { ":" }, 2, StringSplitOptions.None);
            if (readerInfo.Length < 2)
            {
                parsedRequest = result;
                return false;
            }

            string headerName = readerInfo[0].Trim();
            string headerValue = readerInfo[1].Trim();
            if (result.headers.ContainsKey(headerName))
            {
                result.headers[headerName].Add(headerValue);
            }
            else
            {
                result.headers[headerName] = new() { headerValue };
            }

            currentLine++;
        }

        string host;
        if (!result.headers.ContainsKey("Host") || result.headers["Host"].Count != 1)
        {
            parsedRequest = result;
            return false;
        }
        else
        {
            host = result.headers["Host"][0];
        }

        if (!isMethodValid)
        {
            parsedRequest = result;
            return false;
        }

        string scheme = isSecure ? "https" : "http";
        if (!Uri.TryCreate($"{scheme}://{host}{relativeUrl}", UriKind.Absolute, out result.uri))
        {
            parsedRequest = result;
            return false;
        }

        StringBuilder bodyBuilder = new();
        for (; currentLine < requestLines.Length; currentLine++)
        {
            if (bodyBuilder.Length > 0)
            {
                // Need platform independent newlines in the body.
                bodyBuilder.Append("\n");
            }

            bodyBuilder.Append(requestLines[currentLine]);
        }

        result.body = bodyBuilder.ToString();

        // The body follows the first blank line. Without one, there is no body.
        ReadOnlySpan<byte> headEnd = "\r\n\r\n"u8;
        int headLength = requestData.AsSpan().IndexOf(headEnd);
        if (headLength >= 0)
        {
            result.bodyBytes = requestData.AsMemory(headLength + headEnd.Length);
        }

        parsedRequest = result;
        return true;
    }
}
