using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Serializes the tests that temporarily set Entry's process-wide _suppressLogging flag (to keep MegaCrit's
/// Godot-bound Log from running outside a Godot host). Without this the save/restore of that flag from two
/// classes running in parallel can restore it to false while the other test still needs it true.
/// </summary>
[CollectionDefinition("HostCompatibility")]
public sealed class HostCompatibilityCollection
{
}
