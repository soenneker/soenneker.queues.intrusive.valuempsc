using Soenneker.Queues.Intrusive.Abstractions;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Soenneker.Queues.Intrusive.ValueMpsc;

internal static class BatchPublisher<TNode> where TNode : class, IIntrusiveNode<TNode>
{
    internal static void Publish(ref object? tail, ReadOnlySpan<TNode> nodes)
    {
        // Validate before changing caller-owned links. No producer can see the
        // private chain until the exchange, and the consumer acquires it via Next.
        foreach (TNode node in nodes)
            ArgumentNullException.ThrowIfNull(node, nameof(nodes));

        TNode first = nodes[0];
        TNode last = first;
        for (int i = 1; i < nodes.Length; i++)
        {
            TNode next = nodes[i];
            last.Next = next;
            last = next;
        }

        last.Next = null;
        TNode previous = Unsafe.As<TNode>(Interlocked.Exchange(ref tail, last))!;
        Volatile.Write(ref previous.Next, first);
    }
}
