using SilksongCoop.Core.Networking;
using Xunit;

namespace SilksongCoop.Tests
{
    public class SolAdaptiveTickRateTests
    {
        [Theory]
        [InlineData(160f, 0f, 25f)]
        [InlineData(251f, 0f, 20f)]
        [InlineData(401f, 0f, 15f)]
        [InlineData(0f, 3f, 25f)]
        [InlineData(0f, 6f, 20f)]
        [InlineData(0f, 11f, 15f)]
        public void ReductionStopsAtTarget(float rtt, float loss, float target)
        {
            var rate = new AdaptiveTickRate();
            for (int sample = 0; sample <= 8; sample++)
            {
                rate.Update(sample * 0.5f, rtt, loss);
                Assert.Equal(System.Math.Max(target, 28f - 2f * sample), rate.CurrentTickHz);
            }
        }

        [Fact]
        public void RecoveryStopsAtFractionalDefaultAndResetAcceptsNextSample()
        {
            var rate = new AdaptiveTickRate(26.5f);
            rate.Update(0f, 160f, 0f);
            Assert.Equal(25f, rate.CurrentTickHz);
            rate.Update(0.25f, 0f, 0f);
            Assert.Equal(25f, rate.CurrentTickHz);
            rate.Update(0.5f, 0f, 0f);
            Assert.Equal(26f, rate.CurrentTickHz);
            rate.Update(1f, 0f, 0f);
            Assert.Equal(26.5f, rate.CurrentTickHz);
            rate.Reset();
            rate.Update(1f, 160f, 0f);
            Assert.Equal(25f, rate.CurrentTickHz);
        }
    }
}
