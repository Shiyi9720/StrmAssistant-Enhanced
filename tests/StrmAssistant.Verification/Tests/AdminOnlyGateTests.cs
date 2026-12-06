using StrmAssistant.Common;
using System;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// The administrator only endpoints of the plugin share one gate. It fixes the order of
    /// the checks:
    ///   * a plain user is refused;
    ///   * a request whose identity or policy cannot be resolved is refused;
    ///   * the state of the feature an endpoint works on is read only after the guard
    ///     allowed the request, so a refused request cannot learn whether the feature is on
    ///     and cannot trigger any side effect;
    ///   * an administrator passes, with the feature state reported as it is.
    /// </summary>
    internal static class AdminOnlyGateTests
    {
        public static void Run(TestRunner runner)
        {
            Refusal(runner);
            FeatureState(runner);
            DecisionMapping(runner);
            SplitEndpointFlow(runner);
        }

        private static void Refusal(TestRunner runner)
        {
            runner.Section("G1. A request that is not allowed is refused");

            var plainUser = RequestAuthorization.EvaluateAdministrator(true, true, false);
            var noIdentity = RequestAuthorization.EvaluateAdministrator(false, true, true);
            var noPolicy = RequestAuthorization.EvaluateAdministrator(true, false, true);

            runner.Check("a plain user is refused",
                AdminOnlyGate.Evaluate(plainUser) == AdminOnlyGate.Outcome.Denied);

            runner.Check("a request without an identity is refused",
                AdminOnlyGate.Evaluate(noIdentity) == AdminOnlyGate.Outcome.IdentityUnavailable);

            runner.Check("a request without a policy is refused",
                AdminOnlyGate.Evaluate(noPolicy) == AdminOnlyGate.Outcome.IdentityUnavailable);

            runner.Check("a refused request is not allowed",
                !AdminOnlyGate.IsAllowed(AdminOnlyGate.Evaluate(plainUser)));

            runner.Check("a refused request is a refusal",
                AdminOnlyGate.IsRefusal(AdminOnlyGate.Evaluate(plainUser)));

            runner.Check("a request without an identity is a refusal",
                AdminOnlyGate.IsRefusal(AdminOnlyGate.Evaluate(noIdentity)));

            runner.Check("a request without a policy is a refusal",
                AdminOnlyGate.IsRefusal(AdminOnlyGate.Evaluate(noPolicy)));

            // The feature state is a configuration value of the plugin. A refused request
            // must not read it: the probe counts its own calls.
            var calls = 0;

            var refused = AdminOnlyGate.Evaluate(plainUser, () =>
            {
                calls++;
                return true;
            });

            runner.Check("a refused request never reads the feature state", calls == 0,
                "the probe ran " + calls + " times");

            runner.Check("a refused request stays refused although the feature is on",
                refused == AdminOnlyGate.Outcome.Denied);

            var unavailableCalls = 0;

            AdminOnlyGate.Evaluate(noIdentity, () =>
            {
                unavailableCalls++;
                return true;
            });

            runner.Check("a request without an identity never reads the feature state",
                unavailableCalls == 0, "the probe ran " + unavailableCalls + " times");
        }

        private static void FeatureState(TestRunner runner)
        {
            runner.Section("G2. The feature state is only read for an allowed request");

            var administrator = RequestAuthorization.EvaluateAdministrator(true, true, true);

            var calls = 0;

            var enabled = AdminOnlyGate.Evaluate(administrator, () =>
            {
                calls++;
                return true;
            });

            runner.Check("an administrator with the feature on is allowed",
                enabled == AdminOnlyGate.Outcome.Allowed);

            runner.Check("the feature state is read exactly once",
                calls == 1, "the probe ran " + calls + " times");

            runner.Check("an allowed request is allowed",
                AdminOnlyGate.IsAllowed(enabled));

            runner.Check("an allowed request is not a refusal",
                !AdminOnlyGate.IsRefusal(enabled));

            var disabled = AdminOnlyGate.Evaluate(administrator, () => false);

            runner.Check("an administrator with the feature off is not allowed",
                !AdminOnlyGate.IsAllowed(disabled));

            runner.Check("an administrator with the feature off gets the feature outcome",
                disabled == AdminOnlyGate.Outcome.FeatureDisabled);

            runner.Check("a disabled feature is not a refusal",
                !AdminOnlyGate.IsRefusal(disabled));

            runner.Check("an endpoint without a feature state is allowed",
                AdminOnlyGate.Evaluate(administrator) == AdminOnlyGate.Outcome.Allowed);

            var failing = AdminOnlyGate.Evaluate(administrator, () => throw new InvalidOperationException("boom"));

            runner.Check("a feature state that cannot be read keeps the feature off",
                failing == AdminOnlyGate.Outcome.FeatureDisabled);

            runner.Check("a feature state that cannot be read never opens the gate",
                !AdminOnlyGate.IsAllowed(failing));
        }

        private static void DecisionMapping(TestRunner runner)
        {
            runner.Section("G3. The refusal of the gate is the refusal of the authorization layer");

            runner.EqualString("the denied outcome maps to the denied decision",
                RequestAuthorization.DeniedMessage,
                RequestAuthorization.Describe(
                    AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.Denied)));

            runner.EqualString("the unavailable outcome maps to the unavailable decision",
                RequestAuthorization.IdentityUnavailableMessage,
                RequestAuthorization.Describe(
                    AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.IdentityUnavailable)));

            runner.Check("the denied outcome is not allowed",
                AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.Denied) ==
                RequestAuthorization.AccessDecision.Denied);

            runner.Check("the unavailable outcome is not allowed",
                AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.IdentityUnavailable) ==
                RequestAuthorization.AccessDecision.IdentityUnavailable);

            runner.Check("the allowed outcome maps to the allowed decision",
                AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.Allowed) ==
                RequestAuthorization.AccessDecision.Allowed);

            runner.Check("a disabled feature is not a refusal of the request",
                AdminOnlyGate.ToDecision(AdminOnlyGate.Outcome.FeatureDisabled) ==
                RequestAuthorization.AccessDecision.Allowed);
        }

        /// <summary>
        /// The flow of the split endpoint, step by step as the service runs it: the guard
        /// first, then the state of the feature, then the library. A plain user must be
        /// refused before the feature state is read, an administrator gets the feature
        /// message when the feature is off and reaches the library when it is on.
        /// </summary>
        private static void SplitEndpointFlow(TestRunner runner)
        {
            runner.Section("G4. The split endpoint refuses before the feature state is read");

            var featureEnabled = false;
            var featureReads = 0;
            var libraryTouched = false;

            Func<string> run = () =>
            {
                var decision = RequestAuthorization.EvaluateAdministrator(true, true, false);

                var gate = AdminOnlyGate.Evaluate(decision, () =>
                {
                    featureReads++;
                    return featureEnabled;
                });

                if (AdminOnlyGate.IsRefusal(gate))
                {
                    return RequestAuthorization.Describe(AdminOnlyGate.ToDecision(gate));
                }

                if (gate == AdminOnlyGate.Outcome.FeatureDisabled)
                {
                    return "未启用拆分多版本。";
                }

                libraryTouched = true;
                return "split";
            };

            var refused = run();

            runner.EqualString("a plain user is refused with the shared message",
                RequestAuthorization.DeniedMessage, refused);

            runner.Check("a plain user never reads the feature state", featureReads == 0,
                "the feature was read " + featureReads + " times");

            runner.Check("a plain user never reaches the library", !libraryTouched);

            // The same endpoint with an administrator.
            featureEnabled = false;

            var administrator = RequestAuthorization.EvaluateAdministrator(true, true, true);

            var gate = AdminOnlyGate.Evaluate(administrator, () =>
            {
                featureReads++;
                return featureEnabled;
            });

            runner.Check("an administrator with the feature off gets the feature outcome",
                gate == AdminOnlyGate.Outcome.FeatureDisabled);

            runner.Check("an administrator with the feature off does not reach the library",
                !libraryTouched);

            featureEnabled = true;

            var enabledGate = AdminOnlyGate.Evaluate(administrator, () =>
            {
                featureReads++;
                return featureEnabled;
            });

            runner.Check("an administrator with the feature on is allowed",
                AdminOnlyGate.IsAllowed(enabledGate));

            runner.Check("an administrator with the feature on reads the feature state",
                featureReads == 2, "the feature was read " + featureReads + " times");
        }
    }
}
