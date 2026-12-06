using StrmAssistant.Common;
using System;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// The protected endpoints of the plugin must fail closed:
    ///   * a request whose identity cannot be resolved is refused, never let through;
    ///   * a request whose policy cannot be resolved is refused as well;
    ///   * a plain user is refused on administrator only endpoints;
    ///   * a user id that points at somebody else is ignored, the request identity wins.
    /// </summary>
    internal static class RequestAuthorizationTests
    {
        public static void Run(TestRunner runner)
        {
            AdministratorDecision(runner);
            DecisionMessages(runner);
            UserScope(runner);
            UserIdComparison(runner);
        }

        private static void AdministratorDecision(TestRunner runner)
        {
            runner.Section("R1. Administrator check is fail closed");

            runner.Check("administrator is allowed",
                RequestAuthorization.EvaluateAdministrator(true, true, true) ==
                RequestAuthorization.AccessDecision.Allowed);

            runner.Check("plain user is denied",
                RequestAuthorization.EvaluateAdministrator(true, true, false) ==
                RequestAuthorization.AccessDecision.Denied);

            runner.Check("missing identity is refused, not allowed",
                RequestAuthorization.EvaluateAdministrator(false, true, true) ==
                RequestAuthorization.AccessDecision.IdentityUnavailable);

            runner.Check("missing identity without a policy is refused",
                RequestAuthorization.EvaluateAdministrator(false, false, false) ==
                RequestAuthorization.AccessDecision.IdentityUnavailable);

            runner.Check("missing policy is refused even for an administrator flag",
                RequestAuthorization.EvaluateAdministrator(true, false, true) ==
                RequestAuthorization.AccessDecision.IdentityUnavailable);

            runner.Check("missing identity and missing policy is refused",
                RequestAuthorization.EvaluateAdministrator(false, false, true) ==
                RequestAuthorization.AccessDecision.IdentityUnavailable);
        }

        private static void DecisionMessages(TestRunner runner)
        {
            runner.Section("R2. Every refusal carries a message");

            runner.EqualString("denied message",
                RequestAuthorization.DeniedMessage,
                RequestAuthorization.Describe(RequestAuthorization.AccessDecision.Denied));

            runner.EqualString("identity unavailable message",
                RequestAuthorization.IdentityUnavailableMessage,
                RequestAuthorization.Describe(RequestAuthorization.AccessDecision.IdentityUnavailable));

            runner.Check("denied and identity unavailable differ",
                RequestAuthorization.Describe(RequestAuthorization.AccessDecision.Denied) !=
                RequestAuthorization.Describe(RequestAuthorization.AccessDecision.IdentityUnavailable));

            runner.Check("allowed is not a refusal",
                RequestAuthorization.Describe(RequestAuthorization.AccessDecision.Allowed) !=
                RequestAuthorization.DeniedMessage);
        }

        private static void UserScope(TestRunner runner)
        {
            runner.Section("R3. The request identity decides whose data is touched");

            var current = "63c322b7a37141a3b11f04f8418b37d8";

            runner.Check("own id keeps the current user",
                RequestAuthorization.ResolveUserScope(true, current, current) ==
                RequestAuthorization.UserScope.CurrentUser);

            runner.Check("dashed form of the own id keeps the current user",
                RequestAuthorization.ResolveUserScope(true, current,
                    "63c322b7-a371-41a3-b11f-04f8418b37d8") ==
                RequestAuthorization.UserScope.CurrentUser);

            runner.Check("a foreign id is ignored, not honoured",
                RequestAuthorization.ResolveUserScope(true, current,
                    "00000000000000000000000000000001") ==
                RequestAuthorization.UserScope.ForeignUserIgnored);

            runner.Check("an empty id keeps the current user",
                RequestAuthorization.ResolveUserScope(true, current, null) ==
                RequestAuthorization.UserScope.CurrentUser);

            runner.Check("an empty id keeps the current user (empty string)",
                RequestAuthorization.ResolveUserScope(true, current, string.Empty) ==
                RequestAuthorization.UserScope.CurrentUser);

            runner.Check("without an identity nothing may run",
                RequestAuthorization.ResolveUserScope(false, current, current) ==
                RequestAuthorization.UserScope.NoIdentity);

            runner.Check("without an identity id nothing may run",
                RequestAuthorization.ResolveUserScope(true, null, current) ==
                RequestAuthorization.UserScope.NoIdentity);
        }

        private static void UserIdComparison(TestRunner runner)
        {
            runner.Section("R4. User ids are compared by their hex digits");

            runner.Check("same id matches",
                RequestAuthorization.MatchesUser("63c322b7-a371-41a3-b11f-04f8418b37d8",
                    "63c322b7a37141a3b11f04f8418b37d8"));

            runner.Check("upper case matches",
                RequestAuthorization.MatchesUser("63C322B7A37141A3B11F04F8418B37D8",
                    "63c322b7a37141a3b11f04f8418b37d8"));

            runner.Check("braces are ignored",
                RequestAuthorization.MatchesUser("{63c322b7-a371-41a3-b11f-04f8418b37d8}",
                    "63c322b7a37141a3b11f04f8418b37d8"));

            runner.Check("different ids do not match",
                !RequestAuthorization.MatchesUser("63c322b7a37141a3b11f04f8418b37d8",
                    "63c322b7a37141a3b11f04f8418b37d9"));

            runner.Check("an empty id never matches",
                !RequestAuthorization.MatchesUser("63c322b7a37141a3b11f04f8418b37d8", string.Empty));

            runner.Check("a null id never matches",
                !RequestAuthorization.MatchesUser("63c322b7a37141a3b11f04f8418b37d8", null));

            runner.EqualString("normalized id",
                "63c322b7a37141a3b11f04f8418b37d8",
                RequestAuthorization.NormalizeUserId("{63C322B7-A371-41A3-B11F-04F8418B37D8}"));

            runner.EqualString("normalized empty id",
                string.Empty,
                RequestAuthorization.NormalizeUserId(null));

            runner.Check("a whitespace padded id still matches",
                RequestAuthorization.MatchesUser("63c322b7a37141a3b11f04f8418b37d8",
                    "  63c322b7-a371-41a3-b11f-04f8418b37d8  "));
        }
    }
}
