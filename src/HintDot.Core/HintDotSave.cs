using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The player's save, as the game's save provider hands it to the SDK when the player opens the feedback form
    /// (<see cref="HintDotClient.SetFeedbackSaveProvider"/>): either its bytes or the path of its file, with a name and
    /// when it was written. The developer loads it to play from where the player was.
    /// </summary>
    public sealed class HintDotSave
    {
        private HintDotSave(string name, byte[] bytes, string path, DateTime? savedAtUtc)
        {
            Name = name;
            Bytes = bytes;
            Path = path;
            SavedAtUtc = savedAtUtc;
        }

        /// <summary>The name the developer sees and downloads it under, as <c>slot1.sav</c>.</summary>
        public string Name { get; }

        /// <summary>The save's content, or <c>null</c> for a file at <see cref="Path"/>.</summary>
        public byte[] Bytes { get; }

        /// <summary>The save's file, or <c>null</c> for <see cref="Bytes"/>.</summary>
        public string Path { get; }

        /// <summary>
        /// When the game wrote it, UTC, or <c>null</c>: then a file's modification time is used, and for bytes the
        /// moment they were captured.
        /// </summary>
        public DateTime? SavedAtUtc { get; }

        /// <summary>A save the game serialised now, or holds in memory. The bytes are copied when captured.</summary>
        /// <param name="name">the name to download it under; <c>null</c> or empty gives <c>save</c></param>
        /// <param name="bytes">its content</param>
        /// <param name="savedAtUtc">when it was written, UTC; <c>null</c> for the moment it is captured</param>
        public static HintDotSave FromBytes(string name, byte[] bytes, DateTime? savedAtUtc = null)
        {
            return new HintDotSave(name, bytes, null, savedAtUtc);
        }

        /// <summary>A save file on disk, as the game's last checkpoint. It is copied when captured.</summary>
        /// <param name="path">the file</param>
        /// <param name="name">the name to download it under; <c>null</c> gives the file's own name</param>
        /// <param name="savedAtUtc">when it was written, UTC; <c>null</c> for the file's modification time</param>
        public static HintDotSave FromFile(string path, string name = null, DateTime? savedAtUtc = null)
        {
            return new HintDotSave(name, null, path, savedAtUtc);
        }
    }
}
