// The Stride benchmark's program (docs/MIDDLE-END-PLAN.md section 0): the engine's game loop with nothing in the scene, from Stride's
// NuGet packages. tools/nativeaot-time.ps1 publishes it with NativeAOT for the time IL2Native's compile is held to.
using Stride.Engine;

using var game = new Game();
game.Run();
