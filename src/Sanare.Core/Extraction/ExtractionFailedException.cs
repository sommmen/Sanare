namespace Sanare.Core.Extraction;

/// <summary>Thrown when the agent finishes without submitting a result that matches the schema.</summary>
public sealed class ExtractionFailedException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ExtractionFailedException"/> class.</summary>
    public ExtractionFailedException(string message, string? lastSubmissionError = null)
        : base(message)
    {
        LastSubmissionError = lastSubmissionError;
    }

    /// <summary>Gets why the agent's last submission was rejected, if it submitted one.</summary>
    public string? LastSubmissionError { get; }
}
