namespace CheetingBar.Core.Bridge;

/// <summary>
/// Thrown when the active cloud LLM model rejects an attached screenshot/image input
/// (e.g., text-only model returning HTTP 400/404/422 for <c>image_url</c> content).
/// </summary>
public sealed class VisionNotSupportedException(string model, string message) : InvalidOperationException(message)
{
    public string Model { get; } = model;
}
