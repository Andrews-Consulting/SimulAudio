using NAudio.CoreAudioApi;
using SimulAudio.Models;

namespace SimulAudio.Services
{
    public interface IAudioDeviceEnumerator
    {
        List<AudioDeviceInfo> GetOutputDevices();
        List<AudioDeviceInfo> GetInputDevices();
        void SubscribeToDeviceChanges(Action deviceChangedCallback);
        void UnsubscribeFromDeviceChanges();

        /// <summary>
        /// Fires when the OS reports an endpoint state transition (Active / Disabled
        /// / NotPresent / Unplugged). Used by the fan-out worker to preemptively stop
        /// a destination's WasapiOut before its render thread reads from a dead device
        /// and trips a fatal CLR marshaling error (0x80131506).
        /// Handlers must NOT block — they're invoked from the WASAPI notification thread.
        /// </summary>
        event EventHandler<DeviceStateChangedEventArgs>? DeviceStateChanged;
    }

    public class DeviceStateChangedEventArgs : EventArgs
    {
        public string DeviceId { get; }
        public DeviceState NewState { get; }

        public DeviceStateChangedEventArgs(string deviceId, DeviceState newState)
        {
            DeviceId = deviceId;
            NewState = newState;
        }
    }
}
