using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Helpers
{
    /// <summary>
    /// Write-only stream that cuts what it receives into blocks of a fixed size and hands each full
    /// block to <c>stageBlock</c>, for block-blob uploads whose length and metadata are known only at
    /// the end. Unlike the SDK's <c>OpenWriteAsync</c> it never commits by itself: a writer that
    /// fails halfway leaves uncommitted blocks, not a truncated blob.
    /// </summary>
    internal sealed class BlockStagingStream : Stream
    {
        private readonly Func<int, ArraySegment<byte>, CancellationToken, Task> _stageBlock;
        private readonly byte[] _block;
        private int _used;

        public BlockStagingStream(int blockBytes, Func<int, ArraySegment<byte>, CancellationToken, Task> stageBlock)
        {
            _block = new byte[blockBytes];
            _stageBlock = stageBlock;
        }

        /// <summary>Blocks staged so far; their indexes are <c>0 … BlockCount - 1</c>.</summary>
        public int BlockCount { get; private set; }

        /// <summary>Bytes staged so far.</summary>
        public long BytesStaged { get; private set; }

        /// <summary>Stages what is left in the buffer. Call once, after the last write.</summary>
        public async Task StageRemainderAsync(CancellationToken cancellationToken)
        {
            if (_used == 0) return;
            await _stageBlock(BlockCount, new ArraySegment<byte>(_block, 0, _used), cancellationToken).ConfigureAwait(false);
            BlockCount++;
            BytesStaged += _used;
            _used = 0;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (buffer.Length > 0)
            {
                var count = Math.Min(buffer.Length, _block.Length - _used);
                buffer.Slice(0, count).CopyTo(_block.AsMemory(_used));
                _used += count;
                buffer = buffer.Slice(count);
                if (_used == _block.Length) await StageRemainderAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("Blocks are staged over the network; write asynchronously.");

        // A partly filled block stays in the buffer: blocks have to keep their size.
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
