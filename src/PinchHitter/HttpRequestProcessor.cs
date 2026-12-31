// <copyright file="HttpRequestProcessor.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

using System.Collections.Concurrent;
using System.Threading.Tasks;

/// <summary>
/// A processor for managing HTTP requests, including generating responses
/// based on registered resource.
/// </summary>
public class HttpRequestProcessor
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<HttpRequestMethod, HttpRequestHandler>> handlers = new();
    private readonly NotFoundRequestHandler notFoundHandler = new(WebContent.AsHtmlDocument("<h1>404 Not Found</h1><div>The requested resource was not found</div>"));
    private readonly BadRequestHandler invalidRequestHandler = new(WebContent.AsHtmlDocument("<h1>400 Invalid Request</h1><div>The request was invalid or malformed</div>"));

    /// <summary>
    /// Process an HTTP request, returning a response.
    /// </summary>
    /// <param name="connectionId">The ID of the connection from which the received request is to be processed.</param>
    /// <param name="request">The HttpRequest object representing the request.</param>
    /// <returns>An HttpResponse object representing the response.</returns>
    public virtual async Task<HttpResponse> ProcessRequestAsync(string connectionId, HttpRequest request)
    {
        if (request.Uri is not null)
        {
            if (request.IsWebSocketHandshakeRequest)
            {
                return await new WebSocketHandshakeRequestHandler().HandleRequestAsync(connectionId, request).ConfigureAwait(false);
            }
            else
            {
                if (!this.handlers.TryGetValue(request.Uri.AbsolutePath, out ConcurrentDictionary<HttpRequestMethod, HttpRequestHandler>? urlHandlers))
                {
                    return await this.notFoundHandler.HandleRequestAsync(connectionId, request).ConfigureAwait(false);
                }
                else
                {
                    if (!urlHandlers.TryGetValue(request.Method, out HttpRequestHandler? handler))
                    {
                        return await new MethodNotAllowedRequestHandler("<h1>405 Method Not Allowed</h1><div>The requested URL does not support the requested method</div>", [.. urlHandlers.Keys]).HandleRequestAsync(connectionId, request).ConfigureAwait(false);
                    }
                    else
                    {
                        return await handler.HandleRequestAsync(connectionId, request).ConfigureAwait(false);
                    }
                }
            }
        }

        return await this.invalidRequestHandler.HandleRequestAsync(connectionId, request).ConfigureAwait(false);
    }

    /// <summary>
    /// Registers a request handler with the processor for the HTTP GET method.
    /// </summary>
    /// <param name="url">The URL, relative from the root, for which the handler handles requests.</param>
    /// <param name="handler">The handler to register.</param>
    /// <remarks>
    /// The handler is registered for the GET method only. Requests that use any other method for the URL,
    /// including HEAD, receive a "405 Method Not Allowed" response unless a handler is registered for that
    /// method with <see cref="RegisterHandler(string, HttpRequestMethod, HttpRequestHandler)"/>.
    /// </remarks>
    public virtual void RegisterHandler(string url, HttpRequestHandler handler)
    {
        this.RegisterHandler(url, HttpRequestMethod.Get, handler);
    }

    /// <summary>
    /// Registers a request handler with the processor.
    /// </summary>
    /// <param name="url">The URL, relative from the root, for which the handler handles requests.</param>
    /// <param name="method">The HTTP method for which the handler handles requests.</param>
    /// <param name="handler">The handler to register.</param>
    /// <remarks>
    /// Handlers are registered for each method individually, and registering one for GET does not also
    /// register it for HEAD. To respond to both, register the same handler for each. The body is
    /// automatically omitted from the response to a HEAD request. Requests that use a method with no
    /// handler for the URL receive a "405 Method Not Allowed" response.
    /// </remarks>
    public virtual void RegisterHandler(string url, HttpRequestMethod method, HttpRequestHandler handler)
    {
        if (url is null)
        {
            throw new ArgumentNullException(nameof(url), "URL cannot be null or empty");
        }

        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler), "Handler cannot be null");
        }

        // The "url argument is null" case is already handled above.
        string trimmedUrl = url.Trim();
        if (string.IsNullOrEmpty(trimmedUrl))
        {
            throw new ArgumentException("URL cannot be empty or only contain whitespace", nameof(url));
        }

        this.handlers.GetOrAdd(trimmedUrl, _ => new ConcurrentDictionary<HttpRequestMethod, HttpRequestHandler>())[method] = handler;
    }
}
