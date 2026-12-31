// <copyright file="ClientConnectionDataReceivedEventArgs.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// Object containing event data for events raised when data is received by a client connection to the PinchHitter server.
/// </summary>
internal class ClientConnectionDataReceivedEventArgs : EventArgs
{
    private readonly string connectionId;
    private readonly int byteCount;
    private readonly string dataReceived;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientConnectionDataReceivedEventArgs"/> class.
    /// </summary>
    /// <param name="connectionId">The ID of the client connection from which the data is received.</param>
    /// <param name="byteCount">The number of bytes received from the client connection.</param>
    /// <param name="dataReceived">The data received from the client connection.</param>
    public ClientConnectionDataReceivedEventArgs(string connectionId, int byteCount, string dataReceived)
    {
        this.connectionId = connectionId;
        this.byteCount = byteCount;
        this.dataReceived = dataReceived;
    }

    /// <summary>
    /// Gets the ID of the client connection from which the data is received.
    /// </summary>
    public string ConnectionId => this.connectionId;

    /// <summary>
    /// Gets the number of bytes received from the client connection.
    /// </summary>
    public int ByteCount => this.byteCount;

    /// <summary>
    /// Gets the data received from the client connection.
    /// </summary>
    public string DataReceived => this.dataReceived;
}
