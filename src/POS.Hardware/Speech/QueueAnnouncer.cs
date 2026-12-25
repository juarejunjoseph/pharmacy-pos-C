namespace POS.Hardware.Speech;

public interface IQueueAnnouncer
{
    void AnnounceQueueNumber(int queueNumber);
}

public sealed class QueueAnnouncer : IQueueAnnouncer
{
#if WINDOWS
    private readonly System.Speech.Synthesis.SpeechSynthesizer _synthesizer = new();

    public void AnnounceQueueNumber(int queueNumber)
    {
        try
        {
            _synthesizer.SpeakAsyncCancelAll();
            _synthesizer.SpeakAsync($"Queue number {queueNumber}, please proceed to the pharmacy counter.");
        }
        catch
        {
            // Non-fatal: browser queue board also announces via Web Speech API.
        }
    }
#else
    public void AnnounceQueueNumber(int queueNumber)
    {
        // On macOS/Linux/Docker, queue voice announcements are handled by the /queue browser page.
        _ = queueNumber;
    }
#endif
}
