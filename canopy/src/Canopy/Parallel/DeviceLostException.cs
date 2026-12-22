namespace Canopy.Parallel;

/// <summary>A graphics card failed or was taken away.</summary>
sealed class DeviceLostException(string message) : Exception(message);
