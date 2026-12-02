namespace Sanare.Core.Agents;

/// <summary>Thrown when the GitHub Copilot runtime cannot be started or authenticated.</summary>
public sealed class CopilotRuntimeUnavailableException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="CopilotRuntimeUnavailableException"/> class.</summary>
    public CopilotRuntimeUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
