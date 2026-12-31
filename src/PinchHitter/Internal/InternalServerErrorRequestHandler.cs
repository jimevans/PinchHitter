// <copyright file="InternalServerErrorRequestHandler.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Net;
using System.Text;

/// <summary>
/// Handles requests for which the intended handler failed.
/// </summary>
internal sealed class InternalServerErrorRequestHandler : HttpRequestHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="InternalServerErrorRequestHandler"/> class.
    /// </summary>
    internal InternalServerErrorRequestHandler()
        : base(Encoding.UTF8.GetBytes(WebContent.AsHtmlDocument("<h1>500 Internal Server Error</h1><div>The request handler failed. See the server log for details</div>")))
    {
    }

    /// <summary>
    /// Process an HTTP request for which the intended handler failed.
    /// </summary>
    /// <param name="request">The HttpRequest object representing the request.</param>
    /// <returns>An HttpResponse object representing the response.</returns>
    protected override Task<HttpResponse> ProcessRequestAsync(HttpRequest request)
    {
        return Task.FromResult(this.CreateHttpResponse(request.Id, HttpStatusCode.InternalServerError));
    }
}
