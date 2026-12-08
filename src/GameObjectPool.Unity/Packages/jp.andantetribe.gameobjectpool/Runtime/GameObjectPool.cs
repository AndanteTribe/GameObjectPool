#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ObjectReference;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AndanteTribe.Unity.Extensions
{
    /// <summary>
    /// A pool for reusing Unity GameObjects.
    /// </summary>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// using System;
    /// using AndanteTribe.Unity.Extensions;
    /// using UnityEngine;
    ///
    /// public class PoolExample : MonoBehaviour
    /// {
    ///     [SerializeReference]
    ///     IObjectReference<MyComponent> prefab;
    ///
    ///     private async void Start()
    ///     {
    ///         var pool = new GameObjectPool<MyComponent>(transform, prefab, capacity: 4);
    ///
    ///         // Preallocate
    ///         await pool.PreallocateAsync(4);
    ///
    ///         // Rent with using scope for automatic return (access instance via scope.Instance)
    ///         using (var scope = await pool.RentScopeAsync())
    ///         {
    ///             var instance = scope.Instance;
    ///             instance.transform.position = Vector3.zero;
    ///             await Awaitable.WaitForSecondsAsync(1);
    ///         } // Automatically returned when scope exits
    ///     }
    /// }
    /// ]]>
    /// </code>
    /// </example>
    /// <typeparam name="T"></typeparam>
    public sealed class GameObjectPool<T> : IDisposable where T : MonoBehaviour
    {
        /// <summary>
        /// The root object of the pool.
        /// </summary>
        private readonly Transform _root;

        /// <summary>
        /// Reference to the pool's original object.
        /// </summary>
        private readonly IObjectReference<T> _reference;

        /// <summary>
        /// The pool stack.
        /// </summary>
        private readonly List<T> _pool;

        /// <summary>
        /// The number of instances currently in the pool.
        /// </summary>
        public int Count
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _pool.Count;
        }

        public GameObjectPool(Transform root, IObjectReference<T> reference, int capacity = 10)
        {
            _root = root;
            _reference = reference;
            _pool = new List<T>(capacity);
        }

        /// <summary>
        /// Preallocates instances to the pool.
        /// </summary>
        /// <param name="count"></param>
        /// <param name="cancellationToken"></param>
        public ValueTask PreallocateAsync(int count, CancellationToken cancellationToken = default)
        {
            if (count <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask(Task.FromCanceled(cancellationToken));
            }

            return PreallocateCoreAsync(this, count, cancellationToken);

            static async ValueTask PreallocateCoreAsync(GameObjectPool<T> pool, int count, CancellationToken cancellationToken)
            {
                var original = await pool._reference.LoadAsync(cancellationToken);
                var instances = await Object.InstantiateAsync(
                    original,
                    count,
                    new InstantiateParameters
                    {
                        parent = pool._root,
                        worldSpace = true,
#if ENABLE_ORIGINAL_IMMUTABLE
                        originalImmutable = true,
#endif
                    },
                    cancellationToken);
                foreach (var instance in instances)
                {
                    instance.gameObject.SetActive(false);
                    pool._pool.Add(instance);
                }
                pool._pool.TrimExcess();
            }
        }

        /// <summary>
        /// Rents an object from the pool.
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask<T> RentAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask<T>(Task.FromCanceled<T>(cancellationToken));
            }
            if (_pool.Count > 0)
            {
                var last = _pool.Count - 1;
                var instance = _pool[last];
                _pool.RemoveAt(last);
                instance.gameObject.SetActive(true);
                return new ValueTask<T>(instance);
            }

            return RentCoreAsync(this, cancellationToken);

            static async ValueTask<T> RentCoreAsync(GameObjectPool<T> pool, CancellationToken cancellationToken)
            {
                var original = await pool._reference.LoadAsync(cancellationToken);
                var results = await Object.InstantiateAsync(
                    original,
                    1,
                    new InstantiateParameters
                    {
                        parent = pool._root,
                        worldSpace = true,
#if ENABLE_ORIGINAL_IMMUTABLE
                        originalImmutable = true,
#endif
                    },
                    cancellationToken);
                return results[0];
            }
        }

        /// <summary>
        /// Asynchronously rents an instance from the pool (method for use with using statement).
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The rented instance and <see cref="IDisposable"/> for release.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask<RentScope> RentScopeAsync(CancellationToken cancellationToken = default)
        {
            var pending = RentAsync(cancellationToken);
            if (pending.IsCompletedSuccessfully)
            {
                return new ValueTask<RentScope>(new RentScope(this, pending.Result));
            }

            return RentScopeCoreAsync(this, pending);

            static async ValueTask<RentScope> RentScopeCoreAsync(GameObjectPool<T> pool, ValueTask<T> pending)
            {
                var instance = await pending;
                return new RentScope(pool, instance);
            }
        }

        /// <summary>
        /// Returns an object to the pool.
        /// </summary>
        /// <param name="element">The instance to return.</param>
        public void Return(T element)
        {
            if (element != null)
            {
                element.gameObject.SetActive(false);
                element.transform.SetParent(_root);
                _pool.Add(element);
            }
        }

        /// <summary>
        /// Clears the pool.
        /// </summary>
        public void Clear()
        {
            foreach (var item in _pool)
            {
                Object.Destroy(item.gameObject);
            }
            _pool.Clear();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Clear();
            _reference.Dispose();
        }

        /// <summary>
        /// Scope struct for instances rented from the pool.
        /// </summary>
        /// <remarks>
        /// Typically used within a using scope.
        /// </remarks>
        public readonly struct RentScope : IDisposable
        {
            private readonly GameObjectPool<T> _gameObjectPool;

            /// <summary>
            /// The instance rented from the pool.
            /// </summary>
            public readonly T Instance;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal RentScope(GameObjectPool<T> gameObjectPool, T instance)
            {
                _gameObjectPool = gameObjectPool;
                Instance = instance;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void IDisposable.Dispose() => _gameObjectPool.Return(Instance);
        }
    }
}