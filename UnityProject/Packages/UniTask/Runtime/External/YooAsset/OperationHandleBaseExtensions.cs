#if UNITASK_YOOASSET_SUPPORT
using System;
using System.Threading;
using YooAsset;

namespace Cysharp.Threading.Tasks
{
    public static class HandleBaseExtensions
    {
        public static UniTask.Awaiter GetAwaiter(this HandleBase handle)
        {
            return ToUniTask(handle).GetAwaiter();
        }

        public static UniTask WithCancellation(this HandleBase handle, CancellationToken cancellationToken, bool cancelImmediately = false)
        {
            return ToUniTask(handle, cancellationToken: cancellationToken, cancelImmediately: cancelImmediately);
        }

        public static UniTask ToUniTask(this HandleBase handle, IProgress<float> progress = null, PlayerLoopTiming timing = PlayerLoopTiming.Update, CancellationToken cancellationToken = default, bool cancelImmediately = false)
        {
            if (cancellationToken.IsCancellationRequested) return UniTask.FromCanceled(cancellationToken);

            // 注意：句柄已被释放（Release 后 Provider 置空）时 Status 恒为 None、IsDone 恒为 true，无法区分成败，按完成处理（与旧版一致）
            if (!handle.IsValid || handle.IsDone)
            {
                // 快路径：未释放且已完成的句柄可查真实状态，失败必须向上抛异常，禁止把失败吞成成功
                if (handle.IsValid && handle.Status == EOperationStatus.Failed)
                    return UniTask.FromException(new InvalidOperationException(handle.Error));
                return UniTask.CompletedTask;
            }

            return new UniTask(HandleBaseConfiguredSource.Create(handle, timing, progress, cancellationToken, cancelImmediately, out var token), token);
        }

        sealed class HandleBaseConfiguredSource : IUniTaskSource, IPlayerLoopItem, ITaskPoolNode<HandleBaseConfiguredSource>
        {
            static TaskPool<HandleBaseConfiguredSource> pool;
            HandleBaseConfiguredSource nextNode;
            public ref HandleBaseConfiguredSource NextNode => ref nextNode;

            static HandleBaseConfiguredSource()
            {
                TaskPool.RegisterSizeGetter(typeof(HandleBaseConfiguredSource), () => pool.Size);
            }

            HandleBase handle;
            CancellationToken cancellationToken;
            CancellationTokenRegistration cancellationTokenRegistration;
            IProgress<float> progress;
            bool cancelImmediately;
            bool completed;

            UniTaskCompletionSourceCore<AsyncUnit> core;

            HandleBaseConfiguredSource()
            {
            }

            public static IUniTaskSource Create(HandleBase handle, PlayerLoopTiming timing, IProgress<float> progress, CancellationToken cancellationToken, bool cancelImmediately, out short token)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return AutoResetUniTaskCompletionSource.CreateFromCanceled(cancellationToken, out token);
                }

                if (!pool.TryPop(out var result))
                {
                    result = new HandleBaseConfiguredSource();
                }

                result.handle = handle;
                result.progress = progress;
                result.cancellationToken = cancellationToken;
                result.cancelImmediately = cancelImmediately;
                result.completed = false;

                if (cancelImmediately && cancellationToken.CanBeCanceled)
                {
                    result.cancellationTokenRegistration = cancellationToken.RegisterWithoutCaptureExecutionContext(state =>
                    {
                        var source = (HandleBaseConfiguredSource)state;
                        source.HandleCanceled();
                    }, result);
                }

                TaskTracker.TrackActiveTask(result, 3);
                PlayerLoopHelper.AddAction(timing, result);

                // 注意：统一用强类型回调订阅 Handle.Completed，修复 IL2CPP 逆变委托崩溃
                switch (handle)
                {
                    case AssetHandle asset_handle:
                        asset_handle.Completed += result.AssetContinuation;
                        break;
                    case SceneHandle scene_handle:
                        scene_handle.Completed += result.SceneContinuation;
                        break;
                    case SubAssetsHandle sub_asset_handle:
                        sub_asset_handle.Completed += result.SubContinuation;
                        break;
                    case BundleFileHandle bundle_file_handle:
                        bundle_file_handle.Completed += result.BundleFileContinuation;
                        break;
                    case AllAssetsHandle all_assets_handle:
                        all_assets_handle.Completed += result.AllAssetsContinuation;
                        break;
                }

                token = result.core.Version;
                return result;
            }

            void AssetContinuation(AssetHandle firedHandle) => HandleCompleted(firedHandle);
            void SceneContinuation(SceneHandle firedHandle) => HandleCompleted(firedHandle);
            void SubContinuation(SubAssetsHandle firedHandle) => HandleCompleted(firedHandle);
            void BundleFileContinuation(BundleFileHandle firedHandle) => HandleCompleted(firedHandle);
            void AllAssetsContinuation(AllAssetsHandle firedHandle) => HandleCompleted(firedHandle);

            /// <summary>
            /// 事件回调路径的统一结算入口
            /// </summary>
            /// <remarks>
            /// YooAsset 3.x 的 Completed 事件在成功与失败时都会触发（CompleteOperation 不区分成败），
            /// 失败必须 TrySetException 向上抛出，否则会把加载失败吞成成功。
            /// </remarks>
            void HandleCompleted(HandleBase firedHandle)
            {
                // 身份守卫：实例回池复用后，旧句柄迟到的完成回调直接丢弃，防止误结算/误退订新任务
                if (!ReferenceEquals(firedHandle, handle))
                    return;

                RemoveCompleted(firedHandle);

                if (completed) return;

                completed = true;
                if (cancellationToken.IsCancellationRequested)
                {
                    core.TrySetCanceled(cancellationToken);
                }
                else if (firedHandle.Status == EOperationStatus.Failed)
                {
                    core.TrySetException(new InvalidOperationException(firedHandle.Error));
                }
                else
                {
                    core.TrySetResult(AsyncUnit.Default);
                }
            }

            /// <summary>
            /// 取消路径的统一结算入口
            /// </summary>
            void HandleCanceled()
            {
                RemoveCompleted(handle);

                if (completed) return;

                completed = true;
                core.TrySetCanceled(cancellationToken);
            }

            /// <summary>
            /// 退订目标句柄的强类型 Completed 回调
            /// </summary>
            /// <remarks>
            /// 句柄已释放（Release/Provider 销毁）时 Completed 事件访问器会抛 YooHandleInvalidException，
            /// 因此先以 IsValid 守卫跳过；此时迟到的回调由 HandleCompleted 的身份守卫拦截。
            /// </remarks>
            void RemoveCompleted(HandleBase target)
            {
                if (target == null || !target.IsValid) return;

                switch (target)
                {
                    case AssetHandle asset_handle:
                        asset_handle.Completed -= AssetContinuation;
                        break;
                    case SceneHandle scene_handle:
                        scene_handle.Completed -= SceneContinuation;
                        break;
                    case SubAssetsHandle sub_asset_handle:
                        sub_asset_handle.Completed -= SubContinuation;
                        break;
                    case BundleFileHandle bundle_file_handle:
                        bundle_file_handle.Completed -= BundleFileContinuation;
                        break;
                    case AllAssetsHandle all_assets_handle:
                        all_assets_handle.Completed -= AllAssetsContinuation;
                        break;
                }
            }

            public void GetResult(short token)
            {
                try
                {
                    core.GetResult(token);
                }
                finally
                {
                    TryReturn();
                }
            }

            public UniTaskStatus GetStatus(short token)
            {
                return core.GetStatus(token);
            }

            public UniTaskStatus UnsafeGetStatus()
            {
                return core.UnsafeGetStatus();
            }

            public void OnCompleted(Action<object> continuation, object state, short token)
            {
                core.OnCompleted(continuation, state, token);
            }

            public bool MoveNext()
            {
                if (completed)
                {
                    return false;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    completed = true;
                    RemoveCompleted(handle);
                    core.TrySetCanceled(cancellationToken);
                    return false;
                }

                if (handle == null || !handle.IsValid)
                {
                    // 句柄已释放：Status 恒为 None 无法区分成败，按完成处理（与旧版语义一致）
                    completed = true;
                    core.TrySetResult(AsyncUnit.Default);
                    return false;
                }

                // 轮询兜底路径：Completed 事件若因竞态未触发，在此按真实状态结算，失败同样向上抛异常
                if (handle.IsDone)
                {
                    completed = true;
                    RemoveCompleted(handle);
                    if (handle.Status == EOperationStatus.Failed)
                    {
                        core.TrySetException(new InvalidOperationException(handle.Error));
                    }
                    else
                    {
                        core.TrySetResult(AsyncUnit.Default);
                    }
                    return false;
                }

                if (progress != null && handle.IsValid)
                {
                    progress.Report(handle.Progress);
                }

                return true;
            }

            bool TryReturn()
            {
                TaskTracker.RemoveTracking(this);
                // 防御性退订：回池清空 handle 引用前先退订，避免实例复用后旧句柄迟到回调误伤新任务
                RemoveCompleted(handle);
                core.Reset();
                handle = default;
                progress = default;
                cancellationToken = default;
                cancellationTokenRegistration.Dispose();
                return pool.TryPush(this);
            }
        }
    }
}
#endif