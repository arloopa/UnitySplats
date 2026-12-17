// SPDX-License-Identifier: MIT

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using Gsplat.Formats;
using Gsplat.Streaming;
using Unity.Collections;

namespace Gsplat.Editor
{
    // One reader, one owned image per slot. Dedicated consumers avoid blocking the same
    // thread pool that runs the archive reader. No Task or delegate is created per image.
    internal sealed class StreamImageHashes : IDisposable
    {
        readonly Slot[] m_slots;
        readonly CancellationToken m_cancel;
        int m_next;

        internal StreamImageHashes(int count, CancellationToken cancel)
        {
            m_cancel = cancel;
            m_slots = new Slot[count];
            try
            {
                for (int i = 0; i < count; ++i)
                    m_slots[i] = new Slot(cancel);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal int Read(IRawStreamInput input, string key, byte[] digest)
        {
            var slot = m_slots[m_next];
            m_next = (m_next + 1) % m_slots.Length;
            slot.Wait();
            m_cancel.ThrowIfCancellationRequested();
            var bytes = input.Read(key, LocalStreamSource.MaxImageBytes, m_cancel);
            int size = bytes.Length;
            slot.Submit(bytes, digest);
            return size;
        }

        internal void Complete()
        {
            foreach (var slot in m_slots) slot.Wait();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            // Even on a read error, release all borrowed native allocations before returning
            // the CPU lease. Never let a secondary digest failure mask the original exception.
            foreach (var slot in m_slots) slot?.Stop();
        }

        sealed class Slot
        {
            readonly Thread m_thread;
            readonly CancellationToken m_cancel;
            readonly byte[] m_scratch = new byte[BakedStreamHash.ChunkBytes];
            NativeArray<byte> m_bytes;
            byte[] m_digest;
            ExceptionDispatchInfo m_error;
            bool m_stop;

            internal Slot(CancellationToken cancel)
            {
                m_cancel = cancel;
                m_thread = new Thread(Run) { IsBackground = true, Name = "Gsplat source digest" };
                m_thread.Start();
            }

            internal void Wait()
            {
                lock (this)
                {
                    while (m_digest != null) Monitor.Wait(this);
                    m_error?.Throw();
                }
            }

            internal void Submit(NativeArray<byte> bytes, byte[] digest)
            {
                lock (this)
                {
                    m_bytes = bytes;
                    m_digest = digest;
                    Monitor.Pulse(this);
                }
            }

            internal void Stop()
            {
                lock (this)
                {
                    m_stop = true;
                    Monitor.Pulse(this);
                }
                m_thread.Join();
            }

            void Run()
            {
                while (true)
                {
                    lock (this)
                    {
                        while (!m_stop && m_digest == null) Monitor.Wait(this);
                        if (m_digest == null) return;
                    }
                    try
                    {
                        BakedStreamHash.Compute(m_bytes, m_cancel, m_scratch).CopyTo(m_digest, 0);
                    }
                    catch (Exception ex)
                    {
                        m_error = ExceptionDispatchInfo.Capture(ex);
                    }
                    finally
                    {
                        m_bytes.Dispose();
                        lock (this)
                        {
                            m_digest = null;
                            Monitor.Pulse(this);
                        }
                    }
                }
            }
        }
    }
}
