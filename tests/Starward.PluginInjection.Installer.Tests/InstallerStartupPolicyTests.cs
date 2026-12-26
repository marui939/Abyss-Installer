namespace Starward.PluginInjection.Installer.Tests;

public sealed class InstallerStartupPolicyTests
{
    [Fact]
    public void First_interactive_launch_prompts_without_early_handoff_signal()
    {
        DisclaimerStartupDecision decision = InstallerStartupPolicy.EvaluateDisclaimer(isSilent: false, isElevatedChild: false, isValidatedUpdateHandoff: false, hasAcceptedCurrentTerms: false);

        Assert.True(decision.Prompt);
        Assert.False(decision.SignalUpdateReadyBeforePrompt);
    }

    [Fact]
    public void Accepted_terms_skip_prompt_on_normal_and_updated_launches()
    {
        Assert.False(InstallerStartupPolicy.EvaluateDisclaimer(false, false, false, true).Prompt);
        Assert.False(InstallerStartupPolicy.EvaluateDisclaimer(false, false, true, true).Prompt);
    }

    [Fact]
    public void Updated_launch_without_record_prompts_after_signalling_readiness()
    {
        DisclaimerStartupDecision decision = InstallerStartupPolicy.EvaluateDisclaimer(false, false, true, false);

        Assert.True(decision.Prompt);
        Assert.True(decision.SignalUpdateReadyBeforePrompt);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Silent_and_elevated_child_runs_are_intentionally_noninteractive(bool isSilent, bool isElevatedChild)
    {
        DisclaimerStartupDecision decision = InstallerStartupPolicy.EvaluateDisclaimer(isSilent, isElevatedChild, isValidatedUpdateHandoff: false, hasAcceptedCurrentTerms: false);

        Assert.False(decision.Prompt);
        Assert.False(decision.SignalUpdateReadyBeforePrompt);
    }
}
