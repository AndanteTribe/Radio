#if UNITY_6000_6_OR_NEWER && UNITY_EDITOR
#nullable enable

using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using Unity.Loading;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.TestTools;

namespace Radio.Tests
{
    [PrebuildSetup(typeof(ContentDirectoryAudioHubTestBuild))]
    [PostBuildCleanup(typeof(ContentDirectoryAudioHubTestBuild))]
    public class ContentDirectoryAudioHubTests
    {
        private ContentDirectoryHandle _directory;
        private Loadable<AudioClip> _key = null!;
        private GameObject _root = null!;
        private RecordingAudioHub<AudioClip> _original = null!;
        private ContentDirectoryAudioHub _hub = null!;

        [SetUp]
        public void SetUp()
        {
            _directory = ContentLoadManager.RegisterContentDirectory(ContentDirectoryAudioHubTestBuild.OutputPath);
            _key = ContentLoadManager.GetRootAssets<ContentDirectoryAudioHubTestCatalog>(_directory)[0].Clip;
            _root = new GameObject(nameof(ContentDirectoryAudioHubTests));
            _original = new RecordingAudioHub<AudioClip>(_root.AddComponent<AudioSource>());
            _hub = new ContentDirectoryAudioHub(_original);
        }

        [UnityTearDown]
        public IEnumerator TearDown() => UniTask.ToCoroutine(async () =>
        {
            try
            {
                if (_key.Status == LoadableStatus.Loading)
                {
                    await UniTask.WaitUntil(() => _key.Status != LoadableStatus.Loading).Timeout(TimeSpan.FromSeconds(5));
                }
                var clip = _key.Status == LoadableStatus.Loaded ? _key.Target : null;
                _key.Release();
                await WaitUntilReleasedAsync(clip);
            }
            finally
            {
                ContentLoadManager.UnregisterContentDirectory(_directory);
                UnityEngine.Object.DestroyImmediate(_root);
            }
        });

        [UnityTest]
        public IEnumerator RepeatedRequestsReuseTargetUntilCallerReleasesIt() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            _original.PlayHandler = (clip, _) =>
            {
                Assert.That(_key.Target, Is.SameAs(clip), "Playback should use the supplied loadable's target.");
                return UniTask.CompletedTask;
            };
            await _hub.PlayAsync(_key, cts.Token);
            var first = _original.PlayCalls[0].Key;
            Assert.That(_original.PlayCalls[0].CancellationToken, Is.EqualTo(cts.Token));
            AssertLoadedTarget(first);

            await _hub.PlayAsync(_key, cts.Token);
            Assert.That(_original.PlayCalls[1].Key, Is.SameAs(first));

            _key.Release();
            await WaitUntilReleasedAsync(first);
            await _hub.PlayAsync(_key, cts.Token);
            AssertLoadedTarget(_original.PlayCalls[2].Key);
        });

        [UnityTest]
        public IEnumerator PlaybackCompletionCanImmediatelyStartAnotherRequest() => UniTask.ToCoroutine(async () =>
        {
            _original.PlayHandler = (clip, _) =>
            {
                Assert.That(_key.Status, Is.EqualTo(LoadableStatus.Loaded));
                Assert.That(_key.Target, Is.SameAs(clip));
                return UniTask.CompletedTask;
            };

            for (var i = 0; i < 3; i++)
            {
                // Re-enter directly from the previous load's completion, without yielding a frame.
                await _hub.PlayAsync(_key, CancellationToken.None);
            }

            Assert.That(_original.PlayCalls.Count, Is.EqualTo(3));
            AssertLoadedTarget(_original.PlayCalls[2].Key);
        });

        [UnityTest]
        public IEnumerator OverlappingRequestsShareTheLoadAndCompleteIndependently() => UniTask.ToCoroutine(async () =>
        {
            var firstEnd = new UniTaskCompletionSource();
            var secondEnd = new UniTaskCompletionSource();
            _original.PlayHandler = (_, _) => _original.PlayCalls.Count == 1 ? firstEnd.Task : secondEnd.Task;
            var first = _hub.PlayAsync(_key, CancellationToken.None);
            var second = _hub.PlayAsync(_key, CancellationToken.None);
            try
            {
                await UniTask.WaitUntil(() => _original.PlayCalls.Count == 2).Timeout(TimeSpan.FromSeconds(5));
                var clip = _original.PlayCalls[1].Key;
                Assert.That(clip, Is.SameAs(_original.PlayCalls[0].Key));

                firstEnd.TrySetResult();
                await first;
                await UniTask.Yield();
                Assert.That(clip != null, Is.True, "Finishing one playback must not unload the other playback's clip.");
                Assert.That(second.Status.IsCompleted(), Is.False);
                Assert.That(_key.Status, Is.EqualTo(LoadableStatus.Loaded));
                Assert.That(_key.Target, Is.SameAs(clip));

                secondEnd.TrySetResult();
                await second;
                AssertLoadedTarget(clip);
            }
            finally
            {
                firstEnd.TrySetResult();
                secondEnd.TrySetResult();
            }
        });

        [UnityTest]
        public IEnumerator AlreadyLoadedTargetIsPassedStraightToPlayback() => UniTask.ToCoroutine(async () =>
        {
            var callerClip = await _key.LoadAsync();
            var playback = _hub.PlayAsync(_key, CancellationToken.None);
            Assert.That(_original.PlayCalls.Count, Is.EqualTo(1));
            Assert.That(_original.PlayCalls[0].Key, Is.SameAs(callerClip));
            await playback;
            AssertLoadedTarget(callerClip);
        });

        [UnityTest]
        public IEnumerator SeparateLoadablesWithTheSameIdCanBeLoadedAndReleasedIndependently() => UniTask.ToCoroutine(async () =>
        {
            var other = new Loadable<AudioClip>(_key.LoadableObjectId);
            try
            {
                var first = _hub.PlayAsync(_key, CancellationToken.None);
                var second = _hub.PlayAsync(other, CancellationToken.None);
                await UniTask.WhenAll(first, second).Timeout(TimeSpan.FromSeconds(5));

                Assert.That(_original.PlayCalls.Count, Is.EqualTo(2));
                Assert.That(other.Status, Is.EqualTo(LoadableStatus.Loaded));
                AssertLoadedTarget(other.Target);
            }
            finally
            {
                other.Release();
            }
            Assert.That(other.Status, Is.EqualTo(LoadableStatus.None));
            AssertLoadedTarget(_original.PlayCalls[0].Key);
        });

        [UnityTest]
        public IEnumerator CancellingOneLoadRequestKeepsTheOtherRequestAlive() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            var playbackEnd = new UniTaskCompletionSource();
            _original.PlayHandler = (_, _) => playbackEnd.Task;
            var cancelled = _hub.PlayAsync(_key, cts.Token);
            var surviving = _hub.PlayAsync(_key, CancellationToken.None);
            cts.Cancel();
            try
            {
                await AudioHubTestUtility.AssertCanceled(cancelled);
                await UniTask.WaitUntil(() => _original.PlayCalls.Count == 1).Timeout(TimeSpan.FromSeconds(5));
                var clip = _original.PlayCalls[0].Key;
                Assert.That(clip != null, Is.True);
                Assert.That(_key.Target, Is.SameAs(clip));
                Assert.That(surviving.Status.IsCompleted(), Is.False);

                playbackEnd.TrySetResult();
                await surviving;
                AssertLoadedTarget(clip);
            }
            finally
            {
                playbackEnd.TrySetResult();
            }
        });

        [UnityTest]
        public IEnumerator AlreadyCancelledRequestsDoNotLoadOrPlay() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var task = _hub.PlayAsync(_key, cts.Token);
            Assert.That(task.Status, Is.EqualTo(UniTaskStatus.Canceled));
            var exception = await AudioHubTestUtility.AssertThrows<OperationCanceledException>(task);
            Assert.That(exception.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(_original.PlayCalls, Is.Empty);
            Assert.That(_key.Status, Is.EqualTo(LoadableStatus.None));
        });

        [TestCase(false)]
        [TestCase(true)]
        public void NullKeyThrowsAtCallSiteWithoutPlayback(bool cancelFirst)
        {
            using var cts = new CancellationTokenSource();
            if (cancelFirst)
            {
                cts.Cancel();
            }

            var exception = Assert.Throws<ArgumentNullException>(() => _ = _hub.PlayAsync(null!, cts.Token));
            Assert.That(exception!.ParamName, Is.EqualTo("key"));
            Assert.That(_original.PlayCalls, Is.Empty);
            Assert.That(_key.Status, Is.EqualTo(LoadableStatus.None));
        }

        [UnityTest]
        public IEnumerator MissingClipFaultsAllWaitersWithoutPlayback() => UniTask.ToCoroutine(async () =>
        {
            var missingId = LoadableObjectIdEditorUtility.CreateLoadableObjectId(
                new UnityEngine.GUID("0b4262f0cba14f2a8f0a0f1c53127ea8"), FileIdentifierType.PrimaryArtifact, 8300000);
            var missing = new Loadable<AudioClip>(missingId);
            try
            {
                LogAssert.Expect(LogType.Error, new Regex(@"ObjectLoadOperation<UnityEngine\.AudioClip> .* cannot be loaded"));
                var first = _hub.PlayAsync(missing, CancellationToken.None);
                var second = _hub.PlayAsync(missing, CancellationToken.None);

                var firstError = await AudioHubTestUtility.AssertThrows<InvalidOperationException>(first);
                var secondError = await AudioHubTestUtility.AssertThrows<InvalidOperationException>(second);
                Assert.That(firstError.Message, Does.Contain(missingId.ToString()));
                Assert.That(secondError, Is.SameAs(firstError));
                Assert.That(missing.Status, Is.EqualTo(LoadableStatus.Failed));
                Assert.That(_original.PlayCalls, Is.Empty);
            }
            finally
            {
                missing.Release();
            }
        });

        [UnityTest]
        public IEnumerator NewRequestCanJoinAfterAllWaitersCancel() => UniTask.ToCoroutine(async () =>
        {
            using var outer = new CancellationTokenSource();
            using var middle = new CancellationTokenSource();
            var first = _hub.PlayAsync(_key, outer.Token);
            var second = _hub.PlayAsync(_key, middle.Token);
            var third = _hub.PlayAsync(_key, outer.Token);
            middle.Cancel();
            outer.Cancel();
            Assert.That(_key.Status, Is.EqualTo(LoadableStatus.Loading));
            Assert.That(first.Status, Is.EqualTo(UniTaskStatus.Canceled));
            Assert.That(second.Status, Is.EqualTo(UniTaskStatus.Canceled));
            Assert.That(third.Status, Is.EqualTo(UniTaskStatus.Canceled));

            var replacement = _hub.PlayAsync(_key, CancellationToken.None);
            await AudioHubTestUtility.AssertCanceled(first);
            await AudioHubTestUtility.AssertCanceled(second);
            await AudioHubTestUtility.AssertCanceled(third);
            await replacement.Timeout(TimeSpan.FromSeconds(5));
            Assert.That(_original.PlayCalls.Count, Is.EqualTo(1));
            Assert.That(_original.PlayCalls[0].CancellationToken, Is.EqualTo(CancellationToken.None));
        });

        [UnityTest]
        public IEnumerator FirstPlaybackCanCancelAnotherWaiterDuringNotification() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            _original.PlayHandler = (_, _) =>
            {
                cts.Cancel();
                return UniTask.CompletedTask;
            };
            var first = _hub.PlayAsync(_key, CancellationToken.None);
            var second = _hub.PlayAsync(_key, cts.Token);

            await first.Timeout(TimeSpan.FromSeconds(5));
            await AudioHubTestUtility.AssertCanceled(second);
            Assert.That(_original.PlayCalls.Count, Is.EqualTo(1));
        });

        [UnityTest]
        public IEnumerator PlaybackFailurePropagatesAndLeavesTargetLoaded() => UniTask.ToCoroutine(async () =>
        {
            var expected = new InvalidOperationException("Content directory playback failure.");
            _original.PlayHandler = (_, _) => UniTask.FromException(expected);

            var actual = await AudioHubTestUtility.AssertThrows<InvalidOperationException>(
                _hub.PlayAsync(_key, CancellationToken.None));

            Assert.That(actual, Is.SameAs(expected));
            AssertLoadedTarget(_original.PlayCalls[0].Key);
        });

        [UnityTest]
        public IEnumerator PlaybackCancellationPropagatesAndLeavesTargetLoaded() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            _original.PlayHandler = (_, token) => UniTask.Delay(TimeSpan.FromSeconds(10), cancellationToken: token);
            var task = _hub.PlayAsync(_key, cts.Token);
            await UniTask.WaitUntil(() => _original.PlayCalls.Count == 1).Timeout(TimeSpan.FromSeconds(5));
            cts.Cancel();

            await AudioHubTestUtility.AssertCanceled(task);
            AssertLoadedTarget(_original.PlayCalls[0].Key);
        });

        [UnityTest]
        public IEnumerator CancellationDuringLoadingDoesNotStartPlayback() => UniTask.ToCoroutine(async () =>
        {
            using var cts = new CancellationTokenSource();
            var task = _hub.PlayAsync(_key, cts.Token);
            Assert.That(_original.PlayCalls, Is.Empty, "The built clip should load asynchronously.");
            cts.Cancel();

            await AudioHubTestUtility.AssertCanceled(task);
            Assert.That(_original.PlayCalls, Is.Empty);
            await UniTask.WaitUntil(() => _key.Status == LoadableStatus.Loaded).Timeout(TimeSpan.FromSeconds(5));
            Assert.That(_original.PlayCalls, Is.Empty);
            Assert.That(_key.Target != null, Is.True);
        });

        [Test]
        public void AudioSourcesStopAllAndVolumeDelegateToOriginal()
        {
            Assert.That(_hub.AudioSources[0], Is.SameAs(_original.AudioSources[0]));
            _hub.StopAll();
            _hub.ApplyVolume(0.25f);
            Assert.That(_original.StopCount, Is.EqualTo(1));
            Assert.That(_original.AppliedVolumes, Is.EqualTo(new[] { 0.25f }));
        }

        [UnityTest]
        public IEnumerator StopAllLeavesTargetLoaded() => UniTask.ToCoroutine(async () =>
        {
            await _hub.PlayAsync(_key, CancellationToken.None);
            _hub.StopAll();
            Assert.That(_original.StopCount, Is.EqualTo(1));
            AssertLoadedTarget(_original.PlayCalls[0].Key);
        });

        private void AssertLoadedTarget(AudioClip? clip)
        {
            Assert.That(_key.Status, Is.EqualTo(LoadableStatus.Loaded));
            Assert.That(clip != null, Is.True);
            Assert.That(_key.Target, Is.SameAs(clip));
        }

        private static UniTask WaitUntilReleasedAsync(AudioClip? clip) =>
            UniTask.WaitUntil(() => clip == null).Timeout(TimeSpan.FromSeconds(5));
    }

    public sealed class ContentDirectoryAudioHubTestBuild : IPrebuildSetup, IPostBuildCleanup
    {
        private const string AssetFolder = "Assets/__RadioContentDirectoryAudioHubTests";
        internal const string OutputPath = "Library/RadioContentDirectoryAudioHubTests";

        public void Setup()
        {
            Assert.That(AssetDatabase.IsValidFolder(AssetFolder), Is.False, "The test asset folder must be unused.");
            AssetDatabase.CreateFolder("Assets", "__RadioContentDirectoryAudioHubTests");
            try
            {
                var clipPath = $"{AssetFolder}/Clip.wav";
                WriteClip(clipPath);
                AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceSynchronousImport);
                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(clipPath);
                var catalog = ScriptableObject.CreateInstance<ContentDirectoryAudioHubTestCatalog>();
                catalog.Clip = new Loadable<AudioClip>(LoadableObjectIdEditorUtility.CreateLoadableObjectId(clip));
                var catalogPath = $"{AssetFolder}/Catalog.asset";
                AssetDatabase.CreateAsset(catalog, catalogPath);
                AssetDatabase.SaveAssets();
                Directory.CreateDirectory(OutputPath);
                var report = BuildPipeline.BuildContentDirectory(new BuildContentDirectoryParameters
                {
                    name = nameof(ContentDirectoryAudioHubTests),
                    outputPath = OutputPath,
                    rootAssetPaths = new[] { catalogPath },
                    options = BuildContentOptions.FailBuildWhenErrorsLogged,
                });
                Assert.That(report.summary.result, Is.EqualTo(BuildResult.Succeeded));
            }
            finally
            {
                AssetDatabase.DeleteAsset(AssetFolder);
            }
        }

        public void Cleanup()
        {
            if (Directory.Exists(OutputPath))
            {
                Directory.Delete(OutputPath, recursive: true);
            }
        }

        private static void WriteClip(string path)
        {
            const int samples = 4410;
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + samples * sizeof(short));
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(44100);
            writer.Write(44100 * sizeof(short));
            writer.Write((short)sizeof(short));
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(samples * sizeof(short));
            writer.Write(new byte[samples * sizeof(short)]);
        }
    }
}

#endif