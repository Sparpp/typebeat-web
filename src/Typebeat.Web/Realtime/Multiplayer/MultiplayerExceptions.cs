using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime.Multiplayer;

// MIRRORS of the game's multiplayer exception types (Online/Multiplayer/*Exception.cs). A HubException's
// message is the one thing SignalR passes to the caller, and the game's screens show it, so the
// messages are the game's own, word for word.

/// <summary>MIRROR of the game's <c>Online/Multiplayer/InvalidStateException.cs</c>.</summary>
public class InvalidStateException(string message) : HubException(message);

/// <summary>MIRROR of the game's <c>Online/Multiplayer/InvalidStateChangeException.cs</c>.</summary>
public class InvalidStateChangeException(MultiplayerUserState oldState, MultiplayerUserState newState)
    : HubException($"Cannot change from {oldState} to {newState}");

/// <summary>MIRROR of the game's <c>Online/Multiplayer/InvalidPasswordException.cs</c>.</summary>
public class InvalidPasswordException() : HubException("Invalid password");

/// <summary>MIRROR of the game's <c>Online/Multiplayer/NotHostException.cs</c>.</summary>
public class NotHostException() : HubException("User is attempting to perform a host level operation while not the host");

/// <summary>MIRROR of the game's <c>Online/Multiplayer/NotJoinedRoomException.cs</c>.</summary>
public class NotJoinedRoomException() : HubException("This user has not yet joined a multiplayer room.");
