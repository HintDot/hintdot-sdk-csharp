using System;
using System.IO;

namespace HintDotSdk.Core
{
    /*
     * A write-only stream that passes its bytes to another and throws LimitException before the total would pass a
     * limit. The other stream is never disposed by it: its owner keeps it.
     */
    internal sealed class CappedStream : Stream
    {
        private readonly Stream inner;
        private readonly long limit;
        private long written;

        public CappedStream(Stream inner, long limit)
        {
            this.inner = inner;
            this.limit = limit;
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (written + count > limit)
            {
                throw new LimitException();
            }

            inner.Write(buffer, offset, count);
            written += count;
        }

        public override void Flush()
        {
            inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        /* More would be written than the limit allows. */
        public sealed class LimitException : Exception
        {
        }
    }
}
