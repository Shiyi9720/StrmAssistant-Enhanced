using System;

namespace StrmAssistant.Common
{
    /// <summary>
    /// The order of the checks of the administrator only endpoints of the plugin.
    ///
    /// The permission decision is not made here: it comes from
    /// <see cref="RequestAuthorization"/> (and from the shared
    /// <c>AuthorizedApiService</c> in the plugin), which stays fail closed and remains the
    /// only place where the permission rules live. This helper only fixes the order in
    /// which the decision and the optional feature state are evaluated:
    ///
    ///   * the administrator decision is evaluated first;
    ///   * the feature state is read afterwards and only through the lazy probe, so a
    ///     refused request never reads it and cannot learn whether the feature is on;
    ///   * a probe that fails is treated as "the feature is off", it never opens the gate.
    ///
    /// The file is free of any Emby type on purpose: the verification project links it and
    /// pins the rules.
    /// </summary>
    public static class AdminOnlyGate
    {
        /// <summary>The outcome of an administrator only endpoint.</summary>
        public enum Outcome
        {
            /// <summary>The request may run.</summary>
            Allowed,

            /// <summary>The identity is known but it is not an administrator.</summary>
            Denied,

            /// <summary>The identity or its policy could not be resolved.</summary>
            IdentityUnavailable,

            /// <summary>The request may run but the feature is switched off.</summary>
            FeatureDisabled
        }

        /// <summary>
        /// Evaluates the administrator decision and, when the request may run, the state of
        /// the feature the endpoint works on. The probe is only called for an allowed
        /// decision: a refused request never reaches the feature state.
        /// </summary>
        /// <param name="decision">The fail closed decision of the authorization layer.</param>
        /// <param name="featureProbe">
        /// Reads the state of the feature. It is called at most once and only when the
        /// request is allowed. It may be null when the endpoint has no feature state.
        /// </param>
        public static Outcome Evaluate(RequestAuthorization.AccessDecision decision,
            Func<bool> featureProbe = null)
        {
            if (decision == RequestAuthorization.AccessDecision.Denied) return Outcome.Denied;

            if (decision == RequestAuthorization.AccessDecision.IdentityUnavailable)
            {
                return Outcome.IdentityUnavailable;
            }

            if (featureProbe is null) return Outcome.Allowed;

            bool enabled;

            try
            {
                enabled = featureProbe();
            }
            catch (Exception)
            {
                // A feature state that cannot be read keeps the feature switched off.
                return Outcome.FeatureDisabled;
            }

            return enabled ? Outcome.Allowed : Outcome.FeatureDisabled;
        }

        /// <summary>True when the request may continue.</summary>
        public static bool IsAllowed(Outcome outcome)
        {
            return outcome == Outcome.Allowed;
        }

        /// <summary>True when the outcome refuses the request.</summary>
        public static bool IsRefusal(Outcome outcome)
        {
            return outcome == Outcome.Denied || outcome == Outcome.IdentityUnavailable;
        }

        /// <summary>
        /// The authorization decision behind an outcome. A disabled feature is not a
        /// refusal: the request itself was allowed.
        /// </summary>
        public static RequestAuthorization.AccessDecision ToDecision(Outcome outcome)
        {
            switch (outcome)
            {
                case Outcome.Denied:
                    return RequestAuthorization.AccessDecision.Denied;

                case Outcome.IdentityUnavailable:
                    return RequestAuthorization.AccessDecision.IdentityUnavailable;

                default:
                    return RequestAuthorization.AccessDecision.Allowed;
            }
        }
    }
}
