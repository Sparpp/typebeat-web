namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// A room's countdowns, the game's server's <c>ServerMultiplayerRoom</c> countdown region: the host's
/// match start countdown and its stop, auto start, and the forced gameplay start that ends a match's
/// load. Each is a timer in the room's in-memory state (a deploy ends every match, and its timers
/// with it), announced to the room as a <see cref="CountdownStartedEvent"/> when it starts and a
/// <see cref="CountdownStoppedEvent"/> when it ends or is stopped, and listed with the time it has
/// left in every room snapshot. When one runs out its continuation runs under the room's gate, as
/// every other change to the room does.
/// </summary>
public sealed partial class MultiplayerRooms
{
    /// <summary>
    /// The host's countdown to start the match (the game's server's <c>StartMatchCountdown</c>):
    /// only while the room is open, and not when auto start runs the room.
    /// </summary>
    private async Task startMatchCountdownAsync(Room room, TimeSpan duration)
    {
        MultiplayerRules.ValidateCountdown(duration);

        if (room.State != MultiplayerRoomState.Open)
            throw new InvalidStateException("Cannot start a countdown during ongoing play");

        if (room.Settings.AutoStartEnabled)
            throw new InvalidStateException("Cannot start manual countdown if auto-start is enabled");

        await startCountdownAsync(room, new MatchStartCountdown { TimeRemaining = duration }, startMatchAsync);
    }

    /// <summary>
    /// The game's server's <c>StopCountdown(int)</c>: an unknown id is no change; auto start's match
    /// start countdown and the forced gameplay start are the server's and cannot be stopped.
    /// </summary>
    private async Task stopCountdownByIdAsync(Room room, int countdownId)
    {
        var running = room.Countdowns.SingleOrDefault(c => c.Countdown.ID == countdownId);

        if (running == null)
            return;

        switch (running.Countdown)
        {
            case MatchStartCountdown when room.Settings.AutoStartEnabled:
            case ForceGameplayStartCountdown:
            case ServerShuttingDownCountdown:
            case RankedPlayStageCountdown:
                throw new InvalidStateException("Cannot stop the requested countdown");
        }

        await stopCountdownAsync(room, running);
    }

    /// <summary>
    /// Auto start (the open room's arm of the game's server's <c>UpdateRoomStateIfRequired</c>): while
    /// it is on, the current item is unplayed and anyone is Ready, a match start countdown of the
    /// room's auto start duration runs.
    /// </summary>
    private async Task updateAutoStartAsync(Room room)
    {
        if (!room.Settings.AutoStartEnabled)
            return;

        bool shouldHaveCountdown = !room.CurrentItem.Expired && room.Users.Any(u => u.User.State == MultiplayerUserState.Ready);

        if (shouldHaveCountdown && !room.Countdowns.Any(c => c.Countdown is MatchStartCountdown))
            await startCountdownAsync(room, new MatchStartCountdown { TimeRemaining = room.Settings.AutoStartDuration }, startMatchAsync);
    }

    /// <summary>
    /// Starts a countdown (the game's server's <c>StartCountdown</c>). Every countdown type here is
    /// exclusive, so a running one of the same type is stopped first.
    /// </summary>
    private async Task startCountdownAsync(Room room, MultiplayerCountdown countdown, Func<Room, Task>? onComplete)
    {
        await stopAllCountdownsAsync(room, countdown.GetType());

        countdown.ID = ++room.LastCountdownId;

        var running = new RunningCountdown(countdown, countdown.TimeRemaining, Clock.GetUtcNow(), onComplete);
        room.Countdowns.Add(running);

        await fanout.Connections(room.Connections).MatchEvent(new CountdownStartedEvent(copyOf(countdown, countdown.TimeRemaining)));

        _ = runCountdownAsync(room, running);
    }

    private async Task runCountdownAsync(Room room, RunningCountdown running)
    {
        try
        {
            await Task.Delay(running.Duration, Clock, running.Stop.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await room.Gate.WaitAsync();

        try
        {
            // Stopped (or its room closed) while this was waiting for the gate.
            if (room.Closed || running.Stop.IsCancellationRequested || !room.Countdowns.Contains(running))
                return;

            await stopCountdownAsync(room, running);

            if (running.OnComplete != null)
                await running.OnComplete(room);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[room:{RoomId}] The end of countdown {CountdownId} ({Type}) failed.", room.Id, running.Countdown.ID, running.Countdown.GetType().Name);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    private async Task stopCountdownAsync(Room room, RunningCountdown running)
    {
        if (!room.Countdowns.Remove(running))
            return;

        running.Stop.Cancel();
        await fanout.Connections(room.Connections).MatchEvent(new CountdownStoppedEvent(running.Countdown.ID));
    }

    private Task stopAllCountdownsAsync<T>(Room room)
        where T : MultiplayerCountdown
        => stopAllCountdownsAsync(room, typeof(T));

    private async Task stopAllCountdownsAsync(Room room, Type type)
    {
        foreach (var running in room.Countdowns.Where(c => c.Countdown.GetType() == type).ToArray())
            await stopCountdownAsync(room, running);
    }

    /// <summary>A closing room's countdowns end with it: nobody is left to be told.</summary>
    private static void stopAllCountdownsQuietly(Room room)
    {
        foreach (var running in room.Countdowns)
            running.Stop.Cancel();

        room.Countdowns.Clear();
    }

    /// <summary>The running countdowns with the time each has left, for a snapshot (the game's server's <c>TakeSnapshot</c>).</summary>
    private List<MultiplayerCountdown> activeCountdowns(Room room)
    {
        var now = Clock.GetUtcNow();

        return room.Countdowns.Select(c =>
        {
            var remaining = c.StartTime + c.Duration - now;
            return copyOf(c.Countdown, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }).ToList();
    }

    /// <summary>A copy for a message, so the one the room holds is never shared with a send.</summary>
    private static MultiplayerCountdown copyOf(MultiplayerCountdown countdown, TimeSpan remaining)
    {
        MultiplayerCountdown copy = countdown switch
        {
            MatchStartCountdown => new MatchStartCountdown(),
            ForceGameplayStartCountdown => new ForceGameplayStartCountdown(),
            RankedPlayStageCountdown stage => new RankedPlayStageCountdown { Stage = stage.Stage },
            _ => new ServerShuttingDownCountdown(),
        };

        copy.ID = countdown.ID;
        copy.TimeRemaining = remaining;
        return copy;
    }

    private sealed class RunningCountdown(MultiplayerCountdown countdown, TimeSpan duration, DateTimeOffset startTime, Func<Room, Task>? onComplete)
    {
        public readonly MultiplayerCountdown Countdown = countdown;
        public readonly TimeSpan Duration = duration;
        public readonly Func<Room, Task>? OnComplete = onComplete;
        public readonly DateTimeOffset StartTime = startTime;
        public readonly CancellationTokenSource Stop = new CancellationTokenSource();
    }
}
