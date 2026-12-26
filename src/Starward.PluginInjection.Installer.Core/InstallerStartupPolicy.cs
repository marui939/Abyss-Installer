namespace Starward.PluginInjection.Installer;

public readonly record struct DisclaimerStartupDecision(bool Prompt, bool SignalUpdateReadyBeforePrompt);

public static class InstallerStartupPolicy
{
    public static DisclaimerStartupDecision EvaluateDisclaimer(bool isSilent, bool isElevatedChild, bool isValidatedUpdateHandoff, bool hasAcceptedCurrentTerms)
    {
        if (isSilent || isElevatedChild || hasAcceptedCurrentTerms)
        {
            return new DisclaimerStartupDecision(false, false);
        }
        return new DisclaimerStartupDecision(true, isValidatedUpdateHandoff);
    }
}
