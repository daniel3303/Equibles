namespace Equibles.Sec.HostedService.Contracts;

/// <summary>
/// Lets a host hold the chunk replay back while something it cannot know about needs what the
/// replay would use, such as the graphics card that also computes the embeddings.
/// </summary>
public interface IChunkReplayHold
{
    /// <summary>Why the replay must wait, in a few words for its log line, or null when it may run.</summary>
    Task<string> Reason(CancellationToken cancellationToken);
}
