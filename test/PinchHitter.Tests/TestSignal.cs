namespace PinchHitter;

using System.Runtime.CompilerServices;

/// <summary>
/// Waits for conditions the tests depend on, failing the test when one is not met.
/// </summary>
internal static class TestSignal
{
    /// <summary>
    /// How long to wait for something that is expected to happen. It only bounds how long a failing test
    /// takes, so it is far longer than a slow or heavily loaded machine should need.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Asynchronously waits for a semaphore to be released once, failing the test if it is not.
    /// </summary>
    /// <param name="signal">The semaphore, which the code raising the signal releases.</param>
    /// <param name="name">The name of the signal, for the failure message.</param>
    /// <returns>The task object representing the asynchronous operation.</returns>
    public static async Task WaitForSignalAsync(this SemaphoreSlim signal, [CallerArgumentExpression(nameof(signal))] string name = "")
    {
        bool signaled = await signal.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(signaled, $"Timed out waiting for {name}");
    }
}
