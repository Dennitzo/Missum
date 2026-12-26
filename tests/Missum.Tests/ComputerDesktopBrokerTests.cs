using Missum.App.Services;

namespace Missum.Tests;

public sealed class ComputerDesktopBrokerTests
{
    private static readonly Guid Session = Guid.Parse("1cf00108-84e1-4dac-91f6-5a435184e36b");
    private const string Run = "run-1";

    [Fact]
    public async Task ActivationIsRunBoundAndObservationStaysUsable()
    {
        var approval = new FakeApproval();
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        broker.Begin(Session, Run);
        var first = await broker.ObserveAsync(Session, Run);
        Assert.Equal(1, approval.Activations);
        await broker.ExecuteAsync(Session, Run, new(first.ObservationId, "move", X: 1, Y: 1, CoordinateSpace: "pixels"));
        // The model decides when to look again: the same observation serves further actions.
        await broker.ExecuteAsync(Session, Run, new(first.ObservationId, "move", X: 1, Y: 1, CoordinateSpace: "pixels"));
        await broker.ObserveAsync(Session, Run);
        // Only an observation that a newer one replaced is out of date.
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.ExecuteAsync(Session, Run, new(first.ObservationId, "move", X: 1, Y: 1, CoordinateSpace: "pixels")));
        Assert.Equal(1, approval.Activations);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.ObserveAsync(Session, "other"));
        broker.End(Session, Run);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.ObserveAsync(Session, Run));
        Assert.Throws<UnauthorizedAccessException>(() => broker.Begin(Session, Run));
        broker.Begin(Session, "new-run");
    }

    [Fact]
    public async Task ActionsRunDirectlyWithoutApprovalAndOneObservationServesSeveral()
    {
        var approval = new FakeApproval();
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels"));
        Assert.Equal("completed", result.Status);
        Assert.Equal(0, approval.Requests);
        Assert.Single(platform.Actions);
        Assert.NotNull(result.After);
        await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels"));
        Assert.Equal(2, platform.Actions.Count);
    }

    [Fact]
    public void TheInputHoldIsShortLivedAndAlwaysReleases()
    {
        Assert.True(ComputerInputHold.MaximumHold <= TimeSpan.FromSeconds(15));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var hold = ComputerInputHold.Begin();
        hold.Dispose();
        hold.Dispose();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task CancelledActivationAndRunStopDoNotCaptureOrInject()
    {
        var approval = new FakeApproval { Activate = false };
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.ObserveAsync(Session, Run));
        Assert.Equal(0, platform.Captures);
        approval.Activate = true;
        var frame = await broker.ObserveAsync(Session, Run);
        broker.End(Session, Run);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels")));
        Assert.Empty(platform.Actions);
    }

    [Fact]
    public async Task StoppedRunRefusesFurtherActions()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        broker.End(Session, Run);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.ExecuteAsync(Session, Run,
            new(frame.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels")));
        Assert.Empty(platform.Actions);
        Assert.Throws<UnauthorizedAccessException>(() => broker.Begin(Session, Run));
    }

    [Fact]
    public async Task ObservationDoesNotWaitForAPreviousForegroundWindow()
    {
        // Launching or switching programs changes the foreground; the next observation must see it.
        var activity = new FakeForeground(); activity.Pause();
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform, () => activity);
        broker.Begin(Session, Run);
        await broker.ObserveAsync(Session, Run).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, platform.Captures);
        platform.OnCapture = () => activity.ChangeWindow();
        await broker.ObserveAsync(Session, Run).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, platform.Captures);
    }

    [Fact]
    public async Task WindowSwitchesDoNotBlockTheNextAction()
    {
        var activity = new FakeForeground(); var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform, () => activity);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        activity.ChangeWindow(); activity.Pause();
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "move", X: 1, Y: 1, CoordinateSpace: "pixels"))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", result.Status);
        Assert.Single(platform.Actions);
    }

    [Fact]
    public async Task WindowOpenedByTheActionItselfDoesNotFailIt()
    {
        var monitor = new FakeForeground();
        var platform = new FakePlatform { OnExecute = () => monitor.ChangeWindow() };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform, () => monitor);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", X: 1, Y: 1, CoordinateSpace: "pixels"));
        Assert.Equal("completed", result.Status);
        Assert.Single(platform.Actions);
    }

    [Fact]
    public async Task ElementIndexTargetsAMarkedElementWithoutCoordinates()
    {
        var target = new ComputerUiTarget(1, new ComputerUiCandidate("Button", "OK", null, true, 10, 10, 20, 10, ComputerUiSource.Window), 5, 5, 10, 5);
        var platform = new FakePlatform { Targets = [target] };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        Assert.Equal("completed", (await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", ElementIndex: 1))).Status);
        Assert.Equal(1, Assert.Single(platform.Actions).ElementIndex);
        var next = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => broker.ExecuteAsync(Session, Run, new(next.ObservationId, "click", ElementIndex: 2)));
        var third = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<ArgumentException>(() => broker.ExecuteAsync(Session, Run, new(third.ObservationId, "set_value", Text: "x")));
    }

    [Theory]
    [InlineData("right_click")]
    [InlineData("middle_click")]
    [InlineData("double_click")]
    public async Task AllMouseButtonsAreAvailable(string kind)
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, kind, X: 4, Y: 4, CoordinateSpace: "pixels"));
        Assert.Equal(kind, Assert.Single(platform.Actions).Kind);
    }

    [Theory]
    [InlineData("launch", null, null, true)]
    [InlineData("launch", "notepad", null, false)]
    [InlineData("window", null, "explode", true)]
    [InlineData("window", null, "maximize", false)]
    public void LaunchAndWindowActionsAreValidated(string kind, string? target, string? windowAction, bool rejected)
    {
        var frame = new ComputerObservation("frame", [], "image/png", 100, 50, 0, 0, 100, 50, "", 0, []);
        var action = new ComputerAction("frame", kind, Target: target, WindowAction: windowAction);
        if (rejected) Assert.Throws<ArgumentException>(() => ComputerDesktopBroker.ValidateAction(action, frame));
        else ComputerDesktopBroker.ValidateAction(action, frame);
    }

    [Theory]
    [InlineData(1200, 800, false)]
    [InlineData(1200, null, true)]
    [InlineData(10, 800, true)]
    public void ResizeNeedsBothSizes(int? width, int? height, bool rejected)
    {
        var frame = new ComputerObservation("frame", [], "image/png", 100, 50, 0, 0, 100, 50, "", 0, []);
        var action = new ComputerAction("frame", "window", WindowAction: "resize", Width: width, Height: height);
        Assert.Equal(rejected, Record.Exception(() => ComputerDesktopBroker.ValidateAction(action, frame)) is ArgumentException);
    }

    [Fact]
    public async Task FocusActionMarksTheIntendedWindowAsExpected()
    {
        var monitor = new FakeForeground();
        var platform = new FakePlatform { Windows = [new("window-2", "Ziel", 43, 1, 0, 0, 100, 50)] };
        platform.OnExecute = () => Assert.Equal("window-2", monitor.Expected);
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform, () => monitor);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "focus", WindowId: "window-2"));
        Assert.Equal("window-2", monitor.Expected);
    }

    [Fact]
    public async Task RejectsStaleFramesAndMismatchedImageCoordinates()
    {
        var platform = new FakePlatform { Age = ComputerDesktopBroker.ObservationLifetime + TimeSpan.FromMinutes(1) };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var stale = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.ExecuteAsync(Session, Run, new(stale.ObservationId, "click", X: 1, Y: 1, CoordinateSpace: "pixels")));
        platform.Age = TimeSpan.Zero;
        var current = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.ExecuteAsync(Session, Run, new(current.ObservationId, "click", X: 1, Y: 1, CoordinateSpace: "pixels", ImageWidth: 101)));
        var another = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => broker.ExecuteAsync(Session, Run, new(another.ObservationId, "click", X: 100, Y: 1, CoordinateSpace: "pixels")));
    }

    [Theory]
    [InlineData("inspect")]
    [InlineData("move")]
    [InlineData("click")]
    [InlineData("double_click")]
    [InlineData("drag")]
    [InlineData("scroll")]
    public async Task CoordinatesWithoutExplicitSpaceAreRejectedBeforeInputOrApproval(string kind)
    {
        var approval = new FakeApproval(); var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => broker.ExecuteAsync(Session, Run,
            new(frame.ObservationId, kind, X: 10, Y: 10, EndX: 15, EndY: 15, ScrollY: 120)));
        Assert.Contains("coordinateSpace", exception.Message);
        Assert.Equal(0, approval.Requests);
        Assert.Empty(platform.Actions);
    }

    [Fact]
    public async Task ARunThatSaidHowItCountsCoordinatesNeedNotRepeatIt()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new("", "click", X: 500, Y: 500, CoordinateSpace: "normalized1000"));
        await broker.ExecuteAsync(Session, Run, new("", "right_click", X: 250, Y: 500));
        var again = platform.Actions[^1];
        Assert.Equal((platform.Actions[0].X / 2, platform.Actions[0].Y, "pixels"), (again.X, again.Y, again.CoordinateSpace));
        // The run's own word counts, not another run's.
        broker.Begin(Session, "run-2");
        await broker.ObserveAsync(Session, "run-2");
        await Assert.ThrowsAsync<ArgumentException>(() => broker.ExecuteAsync(Session, "run-2", new("", "click", X: 1, Y: 1)));
    }

    [Fact]
    public void RejectsUnknownCoordinateSpacesInsteadOfGuessing()
    {
        var frame = new ComputerObservation("frame", [], "image/png", 100, 50, 0, 0, 100, 50, "", 0, []);
        Assert.Throws<ArgumentException>(() => ComputerDesktopBroker.NormalizeCoordinates(
            new("frame", "click", X: 10, Y: 10, CoordinateSpace: "unknown"), frame));
        Assert.Null(ComputerDesktopBroker.NormalizeCoordinates(new("frame", "type", Text: "Hallo"), frame).CoordinateSpace);
    }

    [Fact]
    public async Task InspectReturnsStructuredElementWithoutExecutingInput()
    {
        var approval = new FakeApproval(); var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "inspect", X: 1, Y: 2, CoordinateSpace: "pixels"));
        Assert.Equal("Example", result.Element?.Name);
        Assert.Equal(0, approval.Requests);
        Assert.Empty(platform.Actions);
    }

    [Fact]
    public async Task VerifiedEditClickAndPlainTextDoNotRequireAdditionalApproval()
    {
        var approval = new FakeApproval();
        var element = new ComputerElement("Eingabe", 50004, 42, true, false, "1.2.3");
        var platform = new FakePlatform { Foreground = new("window", "Test", 42, 1, 0, 0, 100, 50),
            InspectedElement = element, FocusedElement = element, FocusHandle = 7 };
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var first = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(first.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels"));
        var second = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(second.ObservationId, "type", Text: "Hallo"));
        Assert.Equal(0, approval.Requests);
        Assert.Equal(2, platform.Actions.Count);
    }

    [Theory]
    [InlineData(50000, 42, true, false, "1.2.3")]
    [InlineData(50004, 43, true, false, "1.2.3")]
    [InlineData(50004, 42, false, false, "1.2.3")]
    [InlineData(50004, 42, true, true, "1.2.3")]
    [InlineData(50004, 42, true, false, "")]
    public async Task AnyControlCanBeClickedAndTypedIntoDirectly(int controlType, int pid, bool enabled, bool password, string runtimeId)
    {
        var approval = new FakeApproval();
        var element = new ComputerElement("Eingabe", controlType, pid, enabled, password, runtimeId);
        var platform = new FakePlatform { Foreground = new("window", "Test", 42, 1, 0, 0, 100, 50),
            InspectedElement = element, FocusedElement = element, FocusHandle = 7 };
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var first = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(first.ObservationId, "click", X: 2, Y: 3, CoordinateSpace: "pixels"));
        var second = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(second.ObservationId, "type", Text: "Hallo\n"));
        Assert.Equal(0, approval.Requests);
        Assert.Equal(2, platform.Actions.Count);
    }

    [Fact]
    public async Task FocusCanNavigateOnlyToAWindowInTheCurrentObservation()
    {
        var approval = new FakeApproval();
        var platform = new FakePlatform { Windows = [new("window-2", "Zielprogramm", 43, 1, 0, 0, 100, 50)] };
        using var broker = new ComputerDesktopBroker(approval, platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "focus", WindowId: "window-2"));
        Assert.Equal(0, approval.Requests);
        var next = await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.ExecuteAsync(Session, Run,
            new(next.ObservationId, "focus", WindowId: "window-unknown")));
    }

    [Fact]
    public async Task AnActionWithoutAnObservationMeansTheLatestOne()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        // Elements and coordinates need a picture they refer to; a window is named by its id.
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.ExecuteAsync(Session, Run, new("", "click", X: 1, Y: 1, CoordinateSpace: "pixels")));
        Assert.Equal("completed", (await broker.ExecuteAsync(Session, Run, new("", "window", WindowId: "window-1", WindowAction: "maximize"))).Status);
        Assert.Equal("completed", (await broker.ExecuteAsync(Session, Run, new("", "focus", WindowId: "window-1"))).Status);
        await broker.ObserveAsync(Session, Run);
        Assert.Equal("completed", (await broker.ExecuteAsync(Session, Run, new("", "click", X: 1, Y: 1, CoordinateSpace: "pixels"))).Status);
        Assert.Equal(["window", "focus", "click"], platform.Actions.Select(static action => action.Kind));
    }

    [Fact]
    public async Task AScrollWithoutAPlaceGoesOnWhereTheRunScrolledLast()
    {
        var window = new ComputerWindow("window-1", "Liste", 42, 1, 0, 0, 100, 50);
        var platform = new FakePlatform { Foreground = window, Region = new(0, 0, 100, 50) };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        await broker.ObserveAsync(Session, Run);
        async Task<(double?, double?, int?)> Scroll(ComputerAction action)
        {
            Assert.Equal("completed", (await broker.ExecuteAsync(Session, Run, action)).Status);
            var done = platform.Actions[^1];
            return (done.X, done.Y, done.ScrollY);
        }
        // The middle of the window, three notches down; then the place of the last scroll.
        Assert.Equal((50d, 25d, 360), await Scroll(new("", "scroll")));
        Assert.Equal((80d, 10d, 5000), await Scroll(new("", "scroll", X: 80, Y: 10, ScrollY: 5000, CoordinateSpace: "pixels")));
        Assert.Equal((80d, 10d, -120), await Scroll(new("", "scroll", ScrollY: -120)));
        // One turn of the wheel holds no larger number.
        Assert.Equal((80d, 10d, 32_000), await Scroll(new("", "scroll", ScrollY: 1_000_000)));
        // Another window has its own middle.
        platform.Foreground = window with { Id = "window-2" };
        await broker.ObserveAsync(Session, Run);
        Assert.Equal((50d, 25d, 120), await Scroll(new("", "scroll", ScrollY: 120)));
        // On a picture of the whole screen nobody knows what is meant.
        platform.Region = null;
        await broker.ObserveAsync(Session, Run);
        await Assert.ThrowsAsync<ArgumentException>(() => broker.ExecuteAsync(Session, Run, new("", "scroll", ScrollY: 120)));
    }

    [Fact]
    public async Task ScrollingAListTellsThatItsEntriesHaveNames()
    {
        var platform = new FakePlatform { Target = new("Artikel", null, ScrolledList: true) };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "scroll", X: 1, Y: 1, ScrollY: 120, CoordinateSpace: "pixels"));
        Assert.Contains("select mit elementIndex der Liste", result.Message, StringComparison.Ordinal);
        Assert.Equal("Aktion ausgeführt.", ComputerDesktopBroker.ForReader(result.Message));
    }

    [Fact]
    public async Task TextForAPlaceGoesThereAndNotToWhateverHasTheFocus()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        await broker.ObserveAsync(Session, Run);
        await broker.ExecuteAsync(Session, Run, new("", "type", X: 1, Y: 1, Text: "Ada", CoordinateSpace: "pixels"));
        Assert.Equal([("click", 1d, null), ("type", null, "Ada")], platform.Actions.Select(done => (done.Kind, done.X, done.Text)));
        // Outside of the picture there is nothing to type into.
        await Assert.ThrowsAnyAsync<ArgumentException>(() => broker.ExecuteAsync(Session, Run,
            new("", "type", X: 100_000, Y: 1, Text: "Ada", CoordinateSpace: "pixels")));
        Assert.Equal(2, platform.Actions.Count);
    }

    [Fact]
    public void TypedTextGoesToTheWindowTheAgentClickedNotToTheOneThatWasInFront()
    {
        var front = new ComputerWindow("window-1", "Vorn", 1, 1, 0, 0, 100, 50);
        var clicked = new ComputerWindow("window-2", "Angeklickt", 2, 1, 0, 0, 100, 50);
        var taken = DateTimeOffset.UtcNow;
        ComputerFrame Frame(ComputerImageRegion? region) => new(new("frame", [], "image/png", 100, 50, 0, 0, 100, 50, "", 0, [], region),
            [], front, 0, null, taken, Subject: front);
        // The whole desktop: what was clicked since the picture counts, an older click does not.
        Assert.Equal(clicked, WindowsComputerDesktopPlatform.TypingTarget(Frame(null), clicked, taken.AddSeconds(3)));
        Assert.Equal(front, WindowsComputerDesktopPlatform.TypingTarget(Frame(null), clicked, taken.AddSeconds(-3)));
        Assert.Equal(front, WindowsComputerDesktopPlatform.TypingTarget(Frame(null), null, taken.AddSeconds(3)));
        // One window: always that window.
        Assert.Equal(front, WindowsComputerDesktopPlatform.TypingTarget(Frame(new(0, 0, 100, 50)), clicked, taken.AddSeconds(3)));
    }

    [Fact]
    public async Task ALongTextIsNeverTypedKeyByKey()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        await broker.ObserveAsync(Session, Run);
        // Typing holds the user's mouse and keyboard: beyond a few seconds nothing is typed at all.
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => broker.ExecuteAsync(Session, Run,
            new("", "type", Text: new string('a', ComputerDesktopBroker.MaximumTypedCharacters + 1))));
        Assert.Contains("set_value", refused.Message, StringComparison.Ordinal);
        Assert.Empty(platform.Actions);
        await broker.ExecuteAsync(Session, Run, new("", "type", Text: new string('a', ComputerDesktopBroker.MaximumTypedCharacters)));
        Assert.Single(platform.Actions);
    }

    [Fact]
    public async Task WaitingTellsWhatHappenedMeanwhile()
    {
        var platform = new FakePlatform();
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        Assert.Null((await broker.ExecuteAsync(Session, Run, new("", "wait"))).After);
        Assert.Equal(2, platform.Actions[^1].WaitSeconds);
        await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new("", "wait", Seconds: 45));
        Assert.Equal(("45 s gewartet.", "Test"), (result.Outcome, result.After?.ForegroundTitle));
        Assert.Equal(45, platform.Actions[^1].WaitSeconds);
    }

    [Theory]
    [InlineData(1, "Spedition", false)]
    [InlineData(null, "Spedition", true)]
    [InlineData(1, " ", true)]
    public async Task SelectNamesAListAndItsOption(int? element, string option, bool rejected)
    {
        var platform = new FakePlatform { Targets = [new(1, new("ComboBox", "Versandart", null, true, 10, 10, 20, 10, ComputerUiSource.Window), 5, 5, 10, 5)] };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var refused = await Record.ExceptionAsync(() => broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "select", ElementIndex: element, Text: option)));
        Assert.Equal(rejected, refused is ArgumentException);
        Assert.Equal(rejected ? 0 : 1, platform.Actions.Count);
    }

    [Fact]
    public async Task AResultNamesTheControlAndWhatItHoldsNow()
    {
        var platform = new FakePlatform { Target = new("Expressversand", "„Expressversand“ ist jetzt an.") };
        using var broker = new ComputerDesktopBroker(new FakeApproval(), platform);
        broker.Begin(Session, Run);
        var frame = await broker.ObserveAsync(Session, Run);
        var result = await broker.ExecuteAsync(Session, Run, new(frame.ObservationId, "click", X: 1, Y: 1, CoordinateSpace: "pixels"));
        Assert.Equal(("Expressversand", "„Expressversand“ ist jetzt an."), (result.Target, result.Outcome));
        Assert.StartsWith("Aktion ausgeführt. „Expressversand“ ist jetzt an. ", result.Message);
        // The advice at the end is for the model only.
        Assert.Equal("Aktion ausgeführt. „Expressversand“ ist jetzt an.", ComputerDesktopBroker.ForReader(result.Message));
    }

    [Theory]
    [InlineData(0, 100, -1920, 3840, -1920)]
    [InlineData(50, 100, -1920, 3840, 0)]
    [InlineData(99, 100, -1920, 3840, 1881)]
    public void CoordinatesUsePhysicalDesktopBounds(double x, int image, int origin, int extent, int expected) =>
        Assert.Equal(expected, WindowsComputerDesktopPlatform.ToScreenCoordinate(x, image, origin, extent));

    [Theory]
    [InlineData(120, -120)]
    [InlineData(-120, 120)]
    public void ScrollDirectionsMatchScreenCoordinates(int scrollY, int nativeDelta) =>
        Assert.Equal(nativeDelta, WindowsComputerDesktopPlatform.ToMouseWheelDelta(scrollY));

    [Fact]
    public void ConvertsExplicitNormalizedModelCoordinatesUsingActualImageSize()
    {
        var frame = new ComputerObservation("frame", [], "image/png", 3840, 2160, -1920, 0, 3840, 2160, "", 0, []);
        var action = ComputerDesktopBroker.NormalizeCoordinates(new("frame", "click", X: 110, Y: 125,
            CoordinateSpace: "normalized1000"), frame);
        Assert.Equal(422.4, action.X);
        Assert.Equal(270, action.Y);
        Assert.Throws<ArgumentOutOfRangeException>(() => ComputerDesktopBroker.NormalizeCoordinates(
            new("frame", "click", X: 1000, Y: 1, CoordinateSpace: "normalized1000"), frame));
    }

    [Fact]
    public void ChangedTargetPixelsRejectStaleObservation()
    {
        var original = new byte[40 * 40 * 4]; var same = new byte[original.Length];
        Assert.True(WindowsComputerDesktopPlatform.MatchesPatch(original, same, 40, 40, 20, 20));
        same[(20 * 40 + 20) * 4] = 1;
        Assert.False(WindowsComputerDesktopPlatform.MatchesPatch(original, same, 40, 40, 20, 20));
    }

    internal sealed class FakeApproval : IComputerActionApproval
    {
        public bool Activate { get; set; } = true;
        public int Activations { get; private set; }
        public int Requests { get; private set; }
        public ComputerApprovalRequest? LastRequest { get; private set; }
        public ComputerActionDecision Decision { get; set; } = ComputerActionDecision.Execute;
        public Task<bool> ActivateAsync(Guid sessionId, string runId, CancellationToken cancellationToken)
        { Activations++; return Task.FromResult(Activate); }
        public Task<ComputerActionDecision> RequestAsync(ComputerApprovalRequest request, CancellationToken cancellationToken)
        { Requests++; LastRequest = request; return Task.FromResult(Decision); }
    }

    private sealed class FakeForeground : IComputerForegroundMonitor
    {
        private TaskCompletionSource? _pause;
        private bool _allowMissum;
        private long _revision;
        public event Action? UnexpectedForeground;
        public long Revision => _revision;
        public string? Expected { get; private set; }
        public void Expect(string? id) => Expected = id;
        public void AllowMissum(bool allow) => _allowMissum = allow;
        public void ChangeWindow(bool isMissum = false) { if (!isMissum || !_allowMissum) { _revision++; UnexpectedForeground?.Invoke(); } }
        public void Pause() => _pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Resume() => _pause?.TrySetResult();
        public async Task<bool> WaitForExpectedAsync(CancellationToken cancellationToken)
        { if (_pause is null || _pause.Task.IsCompleted) return false; await _pause.Task.WaitAsync(cancellationToken); return true; }
        public void Dispose() { }
    }

    internal sealed class FakePlatform : IComputerDesktopPlatform
    {
        public int Captures { get; private set; }
        public TimeSpan Age { get; set; }
        public IReadOnlyList<ComputerWindow> Windows { get; set; } = [];
        public IReadOnlyList<ComputerUiTarget>? Targets { get; set; }
        public ComputerWindow? Foreground { get; set; }
        public ComputerElement? FocusedElement { get; set; }
        public ComputerElement InspectedElement { get; set; } = new("Example", 50000, 42, true, false);
        public nint FocusHandle { get; set; }
        public ComputerTargetState? Target { get; set; }
        public ComputerImageRegion? Region { get; set; }
        public Action? OnCapture { get; set; }
        public Action? OnExecute { get; set; }
        public List<ComputerAction> Actions { get; } = [];
        public Task<ComputerFrame> CaptureAsync(CancellationToken cancellationToken)
        {
            Captures++;
            OnCapture?.Invoke();
            var view = new ComputerObservation(Guid.NewGuid().ToString("N"), [1, 2, 3], "image/png", 100, 50,
                -1920, 0, 3840, 1080, "Test", 42, Windows, Region);
            return Task.FromResult(new ComputerFrame(view, [], Foreground, FocusHandle, FocusedElement, DateTimeOffset.UtcNow - Age, Targets: Targets, Subject: Foreground));
        }
        public Task ExecuteAsync(ComputerFrame frame, ComputerAction action, bool approved, CancellationToken cancellationToken)
        { OnExecute?.Invoke(); cancellationToken.ThrowIfCancellationRequested(); Actions.Add(action); return Task.CompletedTask; }
        public Task<ComputerElement> InspectAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken) =>
            Task.FromResult(InspectedElement);
        public Task<ComputerTargetState?> DescribeTargetAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken) => Task.FromResult(Target);
        public Task<ComputerAfter?> DescribeAsync(ComputerFrame frame, CancellationToken cancellationToken) =>
            Task.FromResult<ComputerAfter?>(new("Test", "test", [], [], null));
    }
}
