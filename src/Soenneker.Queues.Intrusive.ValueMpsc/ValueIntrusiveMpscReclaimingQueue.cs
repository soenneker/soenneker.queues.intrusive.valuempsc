using Soenneker.Queues.Intrusive.Abstractions;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Soenneker.Queues.Intrusive.ValueMpsc;

/// <summary>
/// An intrusive multi-producer, single-consumer queue that releases each dequeued node for immediate reclamation.
/// </summary>
/// <typeparam name="TNode">The intrusive reference-type node stored in the queue.</typeparam>
/// <remarks>
/// This queue retains a permanent stub internally. Unlike <see cref="ValueIntrusiveMpscQueue{TNode}"/>, a successfully
/// dequeued node is no longer queue-owned and may immediately be cleared, pooled, or enqueued again. Multiple producers
/// may enqueue concurrently, but exactly one consumer may call dequeue methods or <see cref="IsEmpty"/>.
///
/// This is a mutable value type. Store and use one stable instance; do not copy it or pass it by value. The stub passed to
/// the constructor remains queue-owned for the lifetime of the queue and must never be enqueued by a caller.
/// </remarks>
public struct ValueIntrusiveMpscReclaimingQueue<TNode> where TNode : class, IIntrusiveNode<TNode>
{
    // Co-locate the consumer-read stub with the consumer head. The producer path only touches Tail.
    // Only TNode references enter _state, so Unsafe.As skips redundant runtime casts while
    // retaining the non-generic, explicitly padded layout and normal GC tracking/write barriers.
    private CacheLineSeparatedReclaimingReferences _state;

    /// <summary>
    /// Initializes the queue with a permanent stub node.
    /// </summary>
    /// <param name="stub">The node retained as the queue's permanent internal stub.</param>
    public ValueIntrusiveMpscReclaimingQueue(TNode stub)
    {
        ArgumentNullException.ThrowIfNull(stub);

        _state = default;
        _state.Stub = stub;
        stub.Next = null;
        _state.Head = stub;
        _state.Tail = stub;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotInitialized()
        => throw new InvalidOperationException("Queue is not initialized. Use the stub constructor.");

    /// <summary>
    /// Enqueues a node. This method is safe to call concurrently from multiple producer threads.
    /// </summary>
    /// <param name="node">An unlinked node that is not the queue's permanent stub.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Enqueue(TNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (_state.Tail is null)
            ThrowNotInitialized();

        node.Next = null;
        TNode previous = Unsafe.As<TNode>(Interlocked.Exchange(ref _state.Tail, node))!;
        Volatile.Write(ref previous.Next, node);
    }

    /// <summary>
    /// Publishes a batch in span order with one atomic tail exchange. Concurrent producers
    /// cannot interleave nodes within this batch. An empty span has no effect.
    /// </summary>
    /// <param name="nodes">Distinct, non-null nodes exclusively owned by the caller.
    /// Keep the span stable until this method returns. Queue-owned nodes are forbidden.</param>
    public void EnqueueRange(ReadOnlySpan<TNode> nodes)
    {
        if (_state.Tail is null)
            ThrowNotInitialized();

        if (!nodes.IsEmpty)
            BatchPublisher<TNode>.Publish(ref _state.Tail, nodes);
    }

    /// <summary>
    /// Attempts to dequeue a node without spinning.
    /// </summary>
    /// <param name="node">The dequeued, immediately reclaimable node when successful.</param>
    /// <returns><c>true</c> when a node was dequeued; otherwise, <c>false</c>.</returns>
    /// <remarks>
    /// A return value of <c>false</c> may mean either that the queue is empty or that a producer is between publishing
    /// the new tail and linking it from the previous tail.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDequeue(out TNode node)
    {
        TNode? stub = Unsafe.As<TNode>(_state.Stub);
        if (stub is null)
            ThrowNotInitialized();

        return TryDequeueCore(stub!, out node);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryDequeueCore(TNode stub, out TNode node)
    {
        TNode head = Unsafe.As<TNode>(_state.Head)!;
        ref TNode? link = ref head.Next;
        TNode? next = Volatile.Read(ref link);
        bool atStub = ReferenceEquals(head, stub);

        if (atStub)
        {
            if (next is null)
            {
                node = null!;
                return false;
            }

            head = next;
            next = Volatile.Read(ref head.Next);

            // Once the head advances, the permanent stub must not retain a
            // reclaimed node (or its entire chain) until the queue empties.
            if (next is not null)
                link = null;
        }

        if (next is not null)
        {
            _state.Head = next;
            node = head;
            return true;
        }

        if (!ReferenceEquals(head, Volatile.Read(ref _state.Tail)))
        {
            // A producer owns head.Next. Keep the current head until it links.
            // In particular, do not advance past a still-linked stub here.
            node = null!;
            return false;
        }

        // We have reached the last node. Detach it by replacing the tail with the stub,
        // instead of enqueuing the stub and then reading back our own link publication.
        // Clear the stub before the CAS: a producer can link a new node to it immediately
        // after the CAS succeeds. No producer can still own head on success.
        stub.Next = null;
        if (ReferenceEquals(Interlocked.CompareExchange(ref _state.Tail, stub, head), head))
        {
            if (!atStub)
                _state.Head = stub;
            node = head;
            return true;
        }

        // A producer won the tail race. The stub was not published; leave the producer's
        // chain intact and only release head once that producer has finished linking it.
        next = Volatile.Read(ref head.Next);

        if (next is null)
        {
            _state.Head = head;
            node = null!;
            return false;
        }

        _state.Head = next;
        node = head;
        return true;
    }

    /// <summary>
    /// Attempts to dequeue a node, spinning until an in-progress producer publishes its link.
    /// </summary>
    /// <param name="node">The dequeued, immediately reclaimable node when successful.</param>
    /// <returns><c>true</c> when a node was dequeued; otherwise, <c>false</c> when the queue is empty.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDequeueSpinUntilLinked(out TNode node)
    {
        TNode? stub = Unsafe.As<TNode>(_state.Stub);
        if (stub is null)
            ThrowNotInitialized();

        if (TryDequeueCore(stub!, out node))
            return true;

        // Only this consumer can restore a non-stub tail to the stub.
        // Once a producer has exchanged it, a link is guaranteed to follow.
        return !ReferenceEquals(stub, Volatile.Read(ref _state.Tail)) &&
               TryDequeueSpinUntilLinkedSlow(stub!, out node);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryDequeueSpinUntilLinkedSlow(TNode stub, out TNode node)
    {
        var spinner = new SpinWait();

        while (!TryDequeueCore(stub, out node))
            spinner.SpinOnce();

        return true;
    }

    /// <summary>
    /// Determines whether the queue is empty.
    /// </summary>
    /// <returns><c>true</c> when the queue contains no user nodes; otherwise, <c>false</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsEmpty()
    {
        TNode? stub = Unsafe.As<TNode>(_state.Stub);
        if (stub is null)
            ThrowNotInitialized();

        // Only the last-node CAS restores the stub. Avoid touching the shared
        // tail while the consumer already has a non-stub head.
        return ReferenceEquals(_state.Head, stub) && ReferenceEquals(Volatile.Read(ref _state.Tail), stub);
    }
}
