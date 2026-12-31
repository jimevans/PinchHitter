// <copyright file="HttpRequestHandler.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

using System.Net;
using System.Threading.Tasks;
using PinchHitter.Internal;

/// <summary>
/// Handles an HTTP request.
/// </summary>
public abstract class HttpRequestHandler
{
    private static readonly string ServerHeaderValue = $"PinchHitter/{typeof(HttpRequestHandler).Assembly.GetName().Version!.ToString(3)}";

    private readonly ServerObservableEventSource<RequestHandlingEventArgs> onRequestHandlingEvent = new();
    private readonly ServerObservableEventSource<RequestHandledEventArgs> onRequestHandledEvent = new();
    private readonly byte[] data;
    private string mimeType = "text/html;charset=utf-8";

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpRequestHandler"/> class with a byte array.
    /// </summary>
    /// <param name="data">A byte array representing the data of this handler to be served.</param>
    protected HttpRequestHandler(byte[] data)
    {
        this.data = data;
    }

    /// <summary>
    /// Gets the event that occurs before the handler handles the HTTP request.
    /// </summary>
    public ServerObservableEvent<RequestHandlingEventArgs> OnRequestHandling => this.onRequestHandlingEvent;

    /// <summary>
    /// Gets the event that occurs after the handler handles the HTTP request, but before the response is sent to the requester.
    /// </summary>
    public ServerObservableEvent<RequestHandledEventArgs> OnRequestHandled => this.onRequestHandledEvent;

    /// <summary>
    /// Gets the data for this resource as an array of bytes.
    /// </summary>
    public ReadOnlyMemory<byte> Data => this.data;

    /// <summary>
    /// Gets or sets the MIME type of this resource.
    /// </summary>
    public string MimeType { get => this.mimeType; set => this.mimeType = value; }

    /// <summary>
    /// Handles an HTTP request.
    /// </summary>
    /// <param name="connectionId">The connection from which the HTTP request to be handled was received.</param>
    /// <param name="request">The HTTP request to handle.</param>
    /// <returns>The response to the HTTP request.</returns>
    public async Task<HttpResponse> HandleRequestAsync(string connectionId, HttpRequest request)
    {
        await this.onRequestHandlingEvent.NotifyObserversAsync(new RequestHandlingEventArgs(connectionId, request)).ConfigureAwait(false);
        HttpResponse response = await this.ProcessRequestAsync(request).ConfigureAwait(false);

        if (request.IsConnectionCloseRequested)
        {
            response.Headers["Connection"] = new List<string>() { "close" };
        }

        // The version of the response applies only to HTTP/1.1, where it is part of what is sent.
        string httpVersion = request.HttpVersion == Http2MessageConverter.HttpVersion ? request.HttpVersion : response.HttpVersion;
        await this.onRequestHandledEvent.NotifyObserversAsync(new RequestHandledEventArgs(connectionId, response, httpVersion)).ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// Processes an HTTP request.
    /// </summary>
    /// <param name="request">The HTTP request to handle.</param>
    /// <returns>The response to the HTTP request.</returns>
    protected abstract Task<HttpResponse> ProcessRequestAsync(HttpRequest request);

    /// <summary>
    /// Creates an HttpResponse object from this resource.
    /// </summary>
    /// <param name="requestId">The ID of the request to which the response applies.</param>
    /// <param name="statusCode">The HTTP status code of the response.</param>
    /// <returns>The HTTP response to be transmitted.</returns>
    protected HttpResponse CreateHttpResponse(string requestId, HttpStatusCode statusCode)
    {
        HttpResponse response = new(requestId)
        {
            StatusCode = statusCode,
        };
        response.SetBodyContent(this.data);
        this.AddStandardResponseHeaders(response);
        return response;
    }

    /// <summary>
    /// Adds standard HTTP headers to the HTTP response.
    /// </summary>
    /// <param name="response">The HTTP response to which to add the standard HTTP headers.</param>
    protected void AddStandardResponseHeaders(HttpResponse response)
    {
        response.Headers["Connection"] = new List<string>() { "keep-alive" };
        response.Headers["Server"] = new List<string>() { ServerHeaderValue };
        response.Headers["Date"] = new List<string>() { DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'") };
        response.Headers["Content-Type"] = new List<string>() { this.mimeType };
        response.Headers["Content-Length"] = new List<string>() { response.BodyContentBytes.Length.ToString() };
    }
}
