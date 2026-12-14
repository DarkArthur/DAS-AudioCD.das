using DiscCheck.Core.Burning;
using FluentAssertions;
using FsCheck.Xunit;

namespace DiscCheck.Core.Tests.Burning;

public class BurnOutcomeTests
{
    // Feature: disccheck-burn, Property 11: Esito del Burn_Job
    // **Validates: Requirements 12.3**
    [Property(MaxTest = 100)]
    public bool Outcome_IsReadyOnlyWithFullProof_AndDiscardOnAnyProvenDefect(bool writeOk, byte verificationSeed, byte verdictSeed)
    {
        VerificationResult? verification = (verificationSeed % 4) switch { 3 => null, var v => (VerificationResult)v };
        Verdict? verdict = (verdictSeed % 4) switch { 3 => null, var v => (Verdict)v };

        var result = BurnOutcomeEvaluator.Evaluate(writeOk, verification, verdict);

        bool ready = writeOk && verification == VerificationResult.Identical && verdict == Verdict.OK;
        bool discard = !writeOk || verification == VerificationResult.Different || verdict == Verdict.KO;
        var expected = ready ? BurnOutcome.Ready : discard ? BurnOutcome.Discard : BurnOutcome.Review;
        return result.Outcome == expected && result.Reasons.Count > 0;
    }

    [Fact]
    public void VerificationInError_IsNeverReady()
    {
        var result = BurnOutcomeEvaluator.Evaluate(true, VerificationResult.Error, Verdict.OK);

        result.Outcome.Should().Be(BurnOutcome.Review);
        result.Reasons.Should().ContainSingle().Which.Should().Contain("non si è conclusa");
        BurnOutcomeEvaluator.Label(result.Outcome).Should().Be("Da controllare");
    }

    [Fact]
    public void Discard_ListsEveryProvenDefect()
    {
        var result = BurnOutcomeEvaluator.Evaluate(true, VerificationResult.Different, Verdict.KO);

        result.Outcome.Should().Be(BurnOutcome.Discard);
        result.Reasons.Should().HaveCount(2);
    }
}
