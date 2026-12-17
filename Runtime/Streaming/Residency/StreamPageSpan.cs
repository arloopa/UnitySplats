// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal readonly struct StreamPageSpan
    {
        internal readonly PageKey Key;
        internal readonly int Start;
        internal readonly int Count;

        internal StreamPageSpan(PageKey key, int start, int count)
        {
            Key = key;
            Start = start;
            Count = count;
        }

        internal static SpanRange Split(StreamCutMember member, int pageCapacity)
        {
            if (pageCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(pageCapacity));

            return new SpanRange(member, pageCapacity);
        }

        // Pricing can walk the same cut several times in a frame. Pattern-based foreach keeps
        // those walks on the stack; the interface is only for callers that consume an IEnumerable.
        internal readonly struct SpanRange : IEnumerable<StreamPageSpan>
        {
            readonly StreamCutMember m_member;
            readonly int m_capacity;

            internal SpanRange(StreamCutMember member, int capacity)
            {
                m_member = member;
                m_capacity = capacity;
            }

            public Enumerator GetEnumerator() => new(m_member, m_capacity);
            IEnumerator<StreamPageSpan> IEnumerable<StreamPageSpan>.GetEnumerator() => GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        internal struct Enumerator : IEnumerator<StreamPageSpan>
        {
            readonly int m_file, m_capacity;
            int m_offset, m_remaining;

            internal Enumerator(StreamCutMember member, int capacity)
            {
                m_file = member.File;
                m_capacity = capacity;
                m_offset = member.Offset;
                m_remaining = member.Count;
                Current = default;
            }

            public StreamPageSpan Current { get; private set; }
            object IEnumerator.Current => Current;

            public bool MoveNext()
            {
                if (m_remaining <= 0)
                    return false;
                int start = m_offset % m_capacity;
                int count = Math.Min(m_remaining, m_capacity - start);
                Current = new StreamPageSpan(new PageKey((uint)m_file, (uint)(m_offset / m_capacity)), start, count);
                m_offset += count;
                m_remaining -= count;
                return true;
            }

            public void Dispose() { }
            void IEnumerator.Reset() => throw new NotSupportedException();
        }
    }
}
