using Xunit;

// These tests drive real browsers, real Grayjay servers and the user's real Grayjay profile
// (plugins, settings, daemon registry). More importantly, a Grayjay process can only be
// bootstrapped once: upstream StateApp.Startup throws "Connection already set" on a second
// boot in the same process. Everything runs one at a time, and the host is shared through a
// collection fixture.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
