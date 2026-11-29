using System;
using System.IO;

namespace HollowKnightVisionInputReceiver
{
    // The client publishes one request and waits for its acknowledgement. Claim it
    // before advancing the game, even if Windows momentarily denies deletion.
    internal sealed class GymRequestInbox
    {
        private string pending;
        private readonly Func<string, string> read;
        private readonly Action<string> delete;

        internal GymRequestInbox() : this(File.ReadAllText, File.Delete) {}
        internal GymRequestInbox(Func<string, string> read, Action<string> delete)
        {
            this.read = read;
            this.delete = delete;
        }

        internal string Take(string path)
        {
            try {
                if (pending == null) pending = read(path);
                delete(path);
            } catch (FileNotFoundException) when (pending == null) {
                return null;
            } catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) ||
                                          ex.HResult == unchecked((int)0x80070021)) {
                return null;
            }
            var claimed = pending;
            pending = null;
            return claimed;
        }
    }
}
