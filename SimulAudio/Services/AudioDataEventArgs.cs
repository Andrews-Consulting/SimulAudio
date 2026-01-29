namespace SimulAudio.Services
{
    /// <summary>
    /// Carries a captured audio chunk to subscribers.
    /// The Buffer reference is owned by the capture engine and reused on the next callback;
    /// subscribers must copy any bytes they need before the handler returns.
    /// </summary>
    public class AudioDataEventArgs : EventArgs
    {
        public byte[] Buffer { get; }
        public int BytesRecorded { get; }

        public AudioDataEventArgs(byte[] buffer, int bytesRecorded)
        {
            Buffer = buffer;
            BytesRecorded = bytesRecorded;
        }
    }
}
