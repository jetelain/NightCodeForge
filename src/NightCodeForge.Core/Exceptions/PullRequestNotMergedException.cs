namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when attempting to close a task whose external GitHub Pull Request has not yet been merged.
/// </summary>
public sealed class PullRequestNotMergedException : InvalidOperationException
{
    public int PullRequestNumber { get; }
    public string PullRequestState { get; }

    public PullRequestNotMergedException(int pullRequestNumber, string pullRequestState, string message)
        : base(message)
    {
        PullRequestNumber = pullRequestNumber;
        PullRequestState = pullRequestState;
    }
}
