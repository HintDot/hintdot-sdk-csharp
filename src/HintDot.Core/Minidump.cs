using System;
using System.IO;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>What a Windows minidump says about the crash it was written for.</summary>
    public sealed class CrashInfo
    {
        /// <summary>When the dump was written, UTC, to the second.</summary>
        public DateTime At;

        /// <summary>The exception code, e.g. <c>0xC0000005</c> for an access violation.</summary>
        public uint Code;

        /// <summary>
        /// The file name of the module the faulting instruction belongs to (<c>d3d11.dll</c>), without its
        /// folder. <c>null</c> when no listed module holds the address.
        /// </summary>
        public string Module;

        /// <summary>The faulting instruction's offset in <see cref="Module"/>. The absolute address when the module is unknown.</summary>
        public ulong Offset;

        /// <summary>
        /// For an access violation, what the instruction tried: <c>read</c>, <c>write</c> or <c>execute</c>.
        /// Otherwise <c>null</c>.
        /// </summary>
        public string Access;

        /// <summary>For an access violation, the address it could not access. Otherwise <c>null</c>.</summary>
        public ulong? Target;

        /// <summary>The crash report's folder, which holds the dump and the crashed run's <c>Player.log</c>. <c>null</c> when not known.</summary>
        public string Folder;
    }

    /// <summary>
    /// Reads the exception and the module list of a Windows minidump (<c>MINIDUMP_HEADER</c>,
    /// <c>MINIDUMP_EXCEPTION_STREAM</c>, <c>MINIDUMP_MODULE_LIST</c>, documented in Microsoft's
    /// <c>minidumpapiset.h</c> reference). Only those few structures are read, not the whole file.
    /// </summary>
    /// <remarks>Thread-safe: no shared state.</remarks>
    public static class Minidump
    {
        /// <summary>The access violation code: its parameters say what was accessed and how.</summary>
        public const uint AccessViolation = 0xC0000005;

        private const uint Signature = 0x504D444D; /* "MDMP" */
        private const uint ModuleListStream = 4;
        private const uint ExceptionStream = 6;
        private const int ModuleSize = 108;
        private const int MaxModules = 4096;
        private const int MaxNameBytes = 1024;

        /// <summary>
        /// Reads the crash from the dump at <paramref name="path"/>. Returns <c>null</c> for a file that is
        /// not a minidump, is cut short or has no exception. Never throws for I/O.
        /// </summary>
        public static CrashInfo TryRead(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new BinaryReader(stream))
                {
                    return Read(reader);
                }
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static CrashInfo Read(BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            if (stream.Length < 32 || reader.ReadUInt32() != Signature)
            {
                return null;
            }

            reader.ReadUInt32(); /* Version */
            uint streams = reader.ReadUInt32();
            uint directory = reader.ReadUInt32();
            reader.ReadUInt32(); /* CheckSum */
            uint written = reader.ReadUInt32();

            long exceptionAt = -1;
            long modulesAt = -1;
            for (uint i = 0; i < streams && i < 256; i++)
            {
                long entry = directory + (long)i * 12;
                if (entry + 12 > stream.Length)
                {
                    return null;
                }

                stream.Position = entry;
                uint type = reader.ReadUInt32();
                reader.ReadUInt32(); /* DataSize */
                uint rva = reader.ReadUInt32();
                if (type == ExceptionStream)
                {
                    exceptionAt = rva;
                }
                else if (type == ModuleListStream)
                {
                    modulesAt = rva;
                }
            }

            if (exceptionAt < 0 || exceptionAt + 168 > stream.Length)
            {
                return null;
            }

            /* MINIDUMP_EXCEPTION_STREAM: ThreadId, alignment, then MINIDUMP_EXCEPTION. */
            stream.Position = exceptionAt + 8;
            uint code = reader.ReadUInt32();
            reader.ReadUInt32(); /* ExceptionFlags */
            reader.ReadUInt64(); /* ExceptionRecord */
            ulong address = reader.ReadUInt64();
            uint parameters = reader.ReadUInt32();
            reader.ReadUInt32(); /* alignment */
            ulong first = reader.ReadUInt64();
            ulong second = reader.ReadUInt64();

            var crash = new CrashInfo
            {
                At = DateTimeOffset.FromUnixTimeSeconds(written).UtcDateTime,
                Code = code,
                Offset = address,
            };
            if (code == AccessViolation && parameters >= 2)
            {
                crash.Access = first == 0 ? "read" : first == 1 ? "write" : first == 8 ? "execute" : null;
                crash.Target = second;
            }

            if (modulesAt >= 0)
            {
                FindModule(reader, modulesAt, address, crash);
            }

            return crash;
        }

        private static void FindModule(BinaryReader reader, long listAt, ulong address, CrashInfo crash)
        {
            Stream stream = reader.BaseStream;
            if (listAt + 4 > stream.Length)
            {
                return;
            }

            stream.Position = listAt;
            uint count = reader.ReadUInt32();
            for (uint i = 0; i < count && i < MaxModules; i++)
            {
                long at = listAt + 4 + (long)i * ModuleSize;
                if (at + ModuleSize > stream.Length)
                {
                    return;
                }

                stream.Position = at;
                ulong baseOfImage = reader.ReadUInt64();
                uint size = reader.ReadUInt32();
                reader.ReadUInt32(); /* CheckSum */
                reader.ReadUInt32(); /* TimeDateStamp */
                uint nameAt = reader.ReadUInt32();
                if (address >= baseOfImage && address - baseOfImage < size)
                {
                    crash.Module = FileName(ReadName(reader, nameAt));
                    crash.Offset = address - baseOfImage;
                    return;
                }
            }
        }

        /* MINIDUMP_STRING: a byte length, then UTF-16 without the terminator. */
        private static string ReadName(BinaryReader reader, uint at)
        {
            Stream stream = reader.BaseStream;
            if (at + 4L > stream.Length)
            {
                return null;
            }

            stream.Position = at;
            uint length = reader.ReadUInt32();
            if (length > MaxNameBytes || at + 4L + length > stream.Length)
            {
                return null;
            }

            return Encoding.Unicode.GetString(reader.ReadBytes((int)length));
        }

        /* The folder may hold the player's user name: only the file name leaves the device. */
        private static string FileName(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            int slash = path.LastIndexOfAny(new[] { '\\', '/' });
            return slash < 0 ? path : path.Substring(slash + 1);
        }
    }
}
