using System;
using System.IO;

namespace YuppieAudio
{
    /// <summary>
    /// Transparent stream wrapper for Yuppie Psycho's obfuscated .dat music files
    /// (standard Ogg Vorbis streams with the first 4 bytes "OggS" zeroed out).
    /// </summary>
    internal sealed class OggHeaderFixStream : Stream
    {
        private static readonly byte[] OggMagic = { (byte)'O', (byte)'g', (byte)'g', (byte)'S' };
        private readonly Stream _inner;
        private readonly bool _fixHeader;

        public OggHeaderFixStream(string path, bool fixHeader)
        {
            _inner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384);
            _fixHeader = fixHeader;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long startPos = _inner.Position;
            int read = _inner.Read(buffer, offset, count);
            if (_fixHeader && read > 0 && startPos < 4)
            {
                int end = (int)Math.Min(4, startPos + read);
                for (int p = (int)startPos; p < end; p++)
                    buffer[offset + (p - (int)startPos)] = OggMagic[p];
            }
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
