using Shoko.Plugin.PlexReconciler.Shoko;

#if !SHOKO_HAS_DATABASE_NOT_READY
// A stand-in with the full name of the Shoko 6.0.1 type, which Shoko.Abstractions 6.0.0 does not have.
namespace Shoko.Abstractions.Core.Exceptions
{
    internal sealed class DatabaseNotReadyException(string message) : InvalidOperationException(message);
}
#endif

namespace Shoko.Plugin.PlexReconciler.Tests
{
    public sealed class ShokoReadinessTests
    {
        private static Exception NotReady() => new global::Shoko.Abstractions.Core.Exceptions.DatabaseNotReadyException("not ready");

        [Fact]
        public void TheFakeHasTheReadinessTypeName() =>
            Assert.Equal(ShokoReadiness.NotReadyTypeName, NotReady().GetType().FullName);

        [Fact]
        public void ADirectExceptionIsNotReady() => Assert.True(ShokoReadiness.IsNotReady(NotReady()));

        [Fact]
        public void AnInnerExceptionIsNotReady() =>
            Assert.True(ShokoReadiness.IsNotReady(new InvalidOperationException("outer", NotReady())));

        [Fact]
        public void ADoublyNestedExceptionIsNotReady() =>
            Assert.True(ShokoReadiness.IsNotReady(
                new InvalidOperationException("a", new InvalidOperationException("b", NotReady()))));

        [Fact]
        public void AnAggregateMemberIsNotReady() =>
            Assert.True(ShokoReadiness.IsNotReady(new AggregateException(new InvalidOperationException("x"), NotReady())));

        [Fact]
        public void TheWrappedFormIsNotReady() =>
            Assert.True(ShokoReadiness.IsNotReady(new ShokoNotReadyException("Shoko is still starting", NotReady())));

        [Fact]
        public void AnUnrelatedExceptionIsNotNotReady() =>
            Assert.False(ShokoReadiness.IsNotReady(new InvalidOperationException("other", new InvalidOperationException("inner"))));

        [Fact]
        public void NullIsNotNotReady() => Assert.False(ShokoReadiness.IsNotReady(null));
    }
}
