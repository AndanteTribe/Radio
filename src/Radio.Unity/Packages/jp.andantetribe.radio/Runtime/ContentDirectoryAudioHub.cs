#if UNITY_6000_6_OR_NEWER
#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using Unity.Loading;
using UnityEngine;
using UnityEngine.Pool;

namespace Radio
{
    /// <summary>
    /// Plays audio clips from content directory loadables and shares pending loads for the same instance.
    /// </summary>
    /// <remarks>
    /// Register the content directory before playback and keep it registered until all requests complete.
    /// Start and cancel playback requests on the Unity main thread.
    /// Cancelling a request during loading ends only that request's wait; the shared load continues.
    /// The caller releases the loadable after loading and all playbacks have finished.
    /// </remarks>
    public class ContentDirectoryAudioHub : IAudioHub<Loadable<AudioClip>>
    {
        private readonly IAudioHub<AudioClip> _original;
        private readonly Dictionary<Loadable<AudioClip>, List<AutoResetUniTaskCompletionSource>> _loadWaiters = new();

        /// <inheritdoc cref="IAudioHub{T}.AudioSources" />
        public ReadOnlySpan<AudioSource> AudioSources
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _original.AudioSources;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ContentDirectoryAudioHub"/> class.
        /// </summary>
        /// <param name="original">The clip hub that performs playback after loading.</param>
        public ContentDirectoryAudioHub(IAudioHub<AudioClip> original) => _original = original;

        /// <inheritdoc cref="IAudioHub{T}.PlayAsync(T, CancellationToken)" />
        /// <exception cref="InvalidOperationException">The load completed without an audio clip.</exception>
        /// <remarks>
        /// Reuses the supplied loadable and its target. Do not directly release it while Radio is using it.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public UniTask PlayAsync(Loadable<AudioClip> key, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return UniTask.FromCanceled(cancellationToken);
            }
            if (key == null)
            {
                return UniTask.FromException(new ArgumentNullException(nameof(key)));
            }
            return PlayCoreAsync(key, cancellationToken);
        }

        private async UniTask PlayCoreAsync(Loadable<AudioClip> loadable, CancellationToken cancellationToken)
        {
            if (loadable.Status != LoadableStatus.Loaded)
            {
                var waiter = AutoResetUniTaskCompletionSource.Create();
                var task = waiter.Task;
                var startLoad = !_loadWaiters.TryGetValue(loadable, out var waiters);
                if (startLoad)
                {
                    waiters = ListPool<AutoResetUniTaskCompletionSource>.Get();
                    _loadWaiters.Add(loadable, waiters);
                }
                waiters!.Add(waiter);

                CancellationNode? node = null;
                try
                {
                    using var registration = cancellationToken.CanBeCanceled
                        ? RegisterCancellation(loadable, waiter, cancellationToken, out node)
                        : default;
                    if (startLoad)
                    {
                        var awaiter = loadable.LoadAsync().GetAwaiter();
                        if (awaiter.IsCompleted)
                        {
                            CompleteLoad(loadable, awaiter);
                        }
                        else
                        {
                            awaiter.OnCompleted(LoadCompletionNode.Rent(this, loadable, awaiter));
                        }
                    }
                    await task;
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    node?.Return();
                }
            }
            await _original.PlayAsync(loadable.Target, cancellationToken);
        }

        private CancellationTokenRegistration RegisterCancellation(
            Loadable<AudioClip> loadable,
            AutoResetUniTaskCompletionSource waiter,
            CancellationToken token,
            out CancellationNode node)
        {
            node = CancellationNode.Rent(this, loadable, waiter, token);
            return token.UnsafeRegister(static state =>
            {
                var pending = (CancellationNode)state!;
                var waiter = pending.Waiter!;
                if (pending.Hub!._loadWaiters.TryGetValue(pending.Loadable!, out var waiters) && waiters.Remove(waiter))
                {
                    waiter.TrySetCanceled(pending.Token);
                }
            }, node);
        }

        private void CompleteLoad(Loadable<AudioClip> loadable, Awaitable<AudioClip>.Awaiter awaiter)
        {
            Exception? error = null;
            try
            {
                // Consume exactly once, returning the Awaitable to its pool and observing failures.
                if (awaiter.GetResult() == null)
                {
                    error = new InvalidOperationException("Failed to load AudioClip " + loadable.LoadableObjectId + ".");
                }
            }
            catch (Exception exception)
            {
                error = exception;
            }

            // Detach before invoking continuations: cancellation can no longer modify this list.
            _loadWaiters.Remove(loadable, out var waiters);
            try
            {
                foreach (var waiter in waiters)
                {
                    if (error == null)
                    {
                        waiter.TrySetResult();
                    }
                    else
                    {
                        waiter.TrySetException(error);
                    }
                }
            }
            finally
            {
                ListPool<AutoResetUniTaskCompletionSource>.Release(waiters);
            }
        }

        /// <inheritdoc cref="IAudioHub{T}.StopAll" />
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StopAll() => _original.StopAll();

        /// <inheritdoc cref="IAudioHub{T}.ApplyVolume(float)" />
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ApplyVolume(float value) => _original.ApplyVolume(value);

        private sealed class LoadCompletionNode
        {
            private static LoadCompletionNode? s_head;
            private LoadCompletionNode? _next;
            private readonly Action _callback;
            private ContentDirectoryAudioHub? _hub;
            private Loadable<AudioClip>? _loadable;
            private Awaitable<AudioClip>.Awaiter _awaiter;

            private LoadCompletionNode() => _callback = Invoke;

            public static Action Rent(
                ContentDirectoryAudioHub hub,
                Loadable<AudioClip> loadable,
                Awaitable<AudioClip>.Awaiter awaiter)
            {
                var node = s_head ?? new LoadCompletionNode();
                s_head = node._next;
                node._next = null;
                node._hub = hub;
                node._loadable = loadable;
                node._awaiter = awaiter;
                return node._callback;
            }

            private void Invoke()
            {
                var hub = _hub!;
                var loadable = _loadable!;
                var awaiter = _awaiter;
                _hub = null;
                _loadable = null;
                _awaiter = default;
                _next = s_head;
                s_head = this;

                hub.CompleteLoad(loadable, awaiter);
            }
        }

        private sealed class CancellationNode
        {
            private static CancellationNode? s_head;
            private CancellationNode? _next;

            public ContentDirectoryAudioHub? Hub;
            public Loadable<AudioClip>? Loadable;
            public AutoResetUniTaskCompletionSource? Waiter;
            public CancellationToken Token;

            public static CancellationNode Rent(ContentDirectoryAudioHub hub, Loadable<AudioClip> loadable,
                AutoResetUniTaskCompletionSource waiter, CancellationToken token)
            {
                var node = s_head ?? new CancellationNode();
                s_head = node._next;
                node._next = null;
                node.Hub = hub;
                node.Loadable = loadable;
                node.Waiter = waiter;
                node.Token = token;
                return node;
            }

            public void Return()
            {
                Hub = null;
                Loadable = null;
                Waiter = null;
                Token = default;
                _next = s_head;
                s_head = this;
            }
        }
    }
}

#endif
