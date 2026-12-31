namespace PinchHitter;

public class ServerObservableEventTests
{
    [Fact]
    public async Task TestCanHandleObservableEvent()
    {
        string? observedValue = null;
        TestEventSource testEventSource = new();
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        await testEventSource.RaiseTestEventAsync("myValue");
        Assert.NotNull(observedValue);
        Assert.Equal("myValue", observedValue);
    }

    [Fact]
    public async Task TestCanExecuteEventHandlersAsynchronously()
    {
        Task? eventTask = null;
        SemaphoreSlim syncEvent = new(0);
        TestEventSource testEventSource = new();
        ServerEventObserver<TestObservableEventArgs> handler = testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) =>
        {
            TaskCompletionSource taskCompletionSource = new();
            eventTask = taskCompletionSource.Task;
            taskCompletionSource.SetResult();
            syncEvent.Release();
        }, ServerObservableEventHandlerOptions.RunHandlerAsynchronously);

        await testEventSource.RaiseTestEventAsync("myValue");
        await syncEvent.WaitForSignalAsync();
        await eventTask!;
        Assert.True(eventTask!.IsCompletedSuccessfully);
    }
    [Fact]
    public async Task TestCanRemoveObservableEventHandler()
    {
        string? observedValue = null;
        TestEventSource testEventSource = new();
        ServerEventObserver<TestObservableEventArgs> observer = testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        await testEventSource.RaiseTestEventAsync("myValue1");
        Assert.NotNull(observedValue);
        Assert.Equal("myValue1", observedValue);

        observer.Unobserve();
        await testEventSource.RaiseTestEventAsync("myValue2");
        Assert.Equal("myValue1", observedValue);
    }


    [Fact]
    public void TestCannotAddMoreThanMaxObservers()
    {
        string? observedValue = null;
        TestEventSource testEventSource = new(1);
        Assert.Equal(1, testEventSource.TestObservableEvent.MaxObserverCount);
        Assert.Equal(0, testEventSource.TestObservableEvent.CurrentObserverCount);
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        Assert.Equal(1, testEventSource.TestObservableEvent.CurrentObserverCount);
        PinchHitterException exception = Assert.ThrowsAny<PinchHitterException>(() => testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => _ = e.EventValue));
        Assert.Equal("This observable event only allows 1 handler.", exception.Message);

        testEventSource = new(2);
        Assert.Equal(2, testEventSource.TestObservableEvent.MaxObserverCount);
        Assert.Equal(0, testEventSource.TestObservableEvent.CurrentObserverCount);
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        Assert.Equal(1, testEventSource.TestObservableEvent.CurrentObserverCount);
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        Assert.Equal(2, testEventSource.TestObservableEvent.CurrentObserverCount);
        exception = Assert.ThrowsAny<PinchHitterException>(() => testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => _ = e.EventValue));
        Assert.Equal("This observable event only allows 2 handlers.", exception.Message);
    }

    [Fact]
    public void TestToStringReturnsDescription()
    {
        string? observedValue = null;
        TestEventSource testEventSource = new();
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue, ServerObservableEventHandlerOptions.None, "My first handler");
        string eventSourceString = testEventSource.TestObservableEvent.ToString();
        Assert.Equal("ServerObservableEvent<TestObservableEventArgs> with observers:\n    My first handler", eventSourceString);
    }

    [Fact]
    public void TestToStringReturnsDefaultDescription()
    {
        string? observedValue = null;
        TestEventSource testEventSource = new();
        testEventSource.TestObservableEvent.AddObserver((TestObservableEventArgs e) => observedValue = e.EventValue);
        string eventSourceString = testEventSource.TestObservableEvent.ToString();
        Assert.StartsWith("ServerObservableEvent<TestObservableEventArgs> with observers:\n    ServerEventObserver<TestObservableEventArgs> (id:", eventSourceString);
    }

    private class TestEventSource : ServerObservableEvent<TestObservableEventArgs>
    {
        public TestEventSource(int maxObserverCount = 0)
            : base(maxObserverCount)
        {
        }

        public ServerObservableEvent<TestObservableEventArgs> TestObservableEvent => this;

        public async Task RaiseTestEventAsync(string eventValue)
        {
            await this.NotifyObserversAsync(new TestObservableEventArgs(eventValue));
        }
    }

    private class TestObservableEventArgs: EventArgs
    {
        private string eventValue = string.Empty;

        public TestObservableEventArgs(string eventValue)
        {
            this.eventValue = eventValue;
        }

        public string EventValue => this.eventValue;
    }
}
