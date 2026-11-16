#pragma warning disable CA1000 // Do not declare static members on generic types
namespace Gu.Roslyn.AnalyzerExtensions;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;

/// <summary> A cache. </summary>
/// <typeparam name="TValue">The value type.</typeparam>
public static class SyntaxTreeCache<TValue>
{
    private static readonly object Gate = new();
    private static State? current;

    /// <summary>
    /// Start a cache transaction.
    /// </summary>
    /// <param name="compilation">The <see cref="Compilation"/>.</param>
    /// <returns>A <see cref="Transaction"/> that clears the cache when disposed.</returns>
    public static IDisposable Begin(Compilation? compilation)
    {
        return new Transaction(compilation);
    }

    /// <summary>
    /// End a cache transaction, the cache is purged when ref count is zero.
    /// </summary>
    [Obsolete("Dispose the transaction returned by Begin() instead.")]
    public static void End()
    {
        lock (Gate)
        {
            current = null;
        }
    }

    /// <summary>
    /// Get an item from cache or create and add and return.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="valueFactory">The factory for new items.</param>
    /// <returns>The cached value.</returns>
    public static TValue GetOrAdd(SyntaxTree key, Func<SyntaxTree, TValue> valueFactory)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (valueFactory is null)
        {
            throw new ArgumentNullException(nameof(valueFactory));
        }

        State? state;
        lock (Gate)
        {
            state = current;
        }

        if (state is null)
        {
            return valueFactory(key);
        }

        return state.Values.GetOrAdd(key, valueFactory);
    }

    /// <summary>
    /// Get an item for a compilation from cache or create and add and return.
    /// </summary>
    /// <param name="compilation">The <see cref="Compilation"/> the value belongs to.</param>
    /// <param name="key">The cache key.</param>
    /// <param name="valueFactory">The factory for new items.</param>
    /// <returns>The cached value.</returns>
    internal static TValue GetOrAdd(Compilation compilation, SyntaxTree key, Func<SyntaxTree, TValue> valueFactory)
    {
        if (compilation is null)
        {
            throw new ArgumentNullException(nameof(compilation));
        }

        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (valueFactory is null)
        {
            throw new ArgumentNullException(nameof(valueFactory));
        }

        CompilationState? compilationState;
        lock (Gate)
        {
            if (current is null)
            {
                compilationState = null;
            }
            else if (!current.CompilationValues.TryGetValue(compilation, out compilationState))
            {
                compilationState = new CompilationState();
                current.CompilationValues.Add(compilation, compilationState);
            }
        }

        if (compilationState is null)
        {
            return valueFactory(key);
        }

        return compilationState.Values.GetOrAdd(key, valueFactory);
    }

    private sealed class State
    {
        internal ConcurrentDictionary<SyntaxTree, TValue> Values { get; } = new();

        internal Dictionary<Compilation, CompilationState> CompilationValues { get; } = new(CompilationComparer.Default);

        internal int RefCount { get; set; }

        internal int GlobalRefCount { get; set; }
    }

    private sealed class CompilationState
    {
        internal ConcurrentDictionary<SyntaxTree, TValue> Values { get; } = new();

        internal int RefCount { get; set; }
    }

    /// <summary>
    /// A transaction that decrements ref count when disposed.
    /// </summary>
    private sealed class Transaction : IDisposable
    {
        private readonly Compilation? compilation;
        private State? state;

        /// <summary>
        /// Initializes a new instance of the <see cref="Transaction"/> class.
        /// </summary>
        /// <param name="compilation">The <see cref="Compilation"/>.</param>
        internal Transaction(Compilation? compilation)
        {
            this.compilation = compilation;
            lock (Gate)
            {
                this.state = current ??= new State();
                this.state.RefCount++;
                if (compilation is null)
                {
                    this.state.GlobalRefCount++;
                }
                else
                {
                    if (!this.state.CompilationValues.TryGetValue(compilation, out var compilationState))
                    {
                        compilationState = new CompilationState();
                        this.state.CompilationValues.Add(compilation, compilationState);
                    }

                    compilationState.RefCount++;
                }
            }
        }

        /// <summary>
        /// Finalizes an instance of the <see cref="Transaction"/> class.
        /// </summary>
        ~Transaction()
        {
#pragma warning disable IDISP023 // Don't use reference types in finalizer context.
            this.Purge();
#pragma warning restore IDISP023 // Don't use reference types in finalizer context.
        }

        /// <inheritdoc />
        public void Dispose()
        {
            this.Purge();
            GC.SuppressFinalize(this);
        }

        private void Purge()
        {
            var state = Interlocked.Exchange(ref this.state, null);
            if (state is null)
            {
                return;
            }

            lock (Gate)
            {
                state.RefCount--;
                if (this.compilation is null)
                {
                    state.GlobalRefCount--;
                    if (state.GlobalRefCount == 0)
                    {
                        var unused = new List<Compilation>();
                        foreach (var pair in state.CompilationValues)
                        {
                            if (pair.Value.RefCount == 0)
                            {
                                unused.Add(pair.Key);
                            }
                        }

                        foreach (var compilation in unused)
                        {
                            _ = state.CompilationValues.Remove(compilation);
                        }
                    }
                }
                else if (state.CompilationValues.TryGetValue(this.compilation, out var compilationState))
                {
                    compilationState.RefCount--;
                    if (compilationState.RefCount == 0 &&
                        state.GlobalRefCount == 0)
                    {
                        _ = state.CompilationValues.Remove(this.compilation);
                    }
                }

                if (state.RefCount == 0 &&
                    ReferenceEquals(current, state))
                {
                    current = null;
                }
            }
        }
    }

    private sealed class CompilationComparer : IEqualityComparer<Compilation>
    {
        internal static readonly CompilationComparer Default = new();

        private CompilationComparer()
        {
        }

        public bool Equals(Compilation? x, Compilation? y) => ReferenceEquals(x, y);

        public int GetHashCode(Compilation obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
