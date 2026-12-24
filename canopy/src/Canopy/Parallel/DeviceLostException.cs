namespace Canopy.Parallel;

/// <summary>A graphics card failed or was taken away.</summary>
sealed class DeviceLostException(string message) : Exception(message)
{
    /// <summary>How the message begins if the device was given up because it had no memory left. <c>canopy-webgpu.js</c> says the same.</summary>
    public const string NoMemory = "The device has no memory left.";

    public bool IsOutOfMemory => Message.StartsWith(NoMemory, StringComparison.Ordinal);
}
