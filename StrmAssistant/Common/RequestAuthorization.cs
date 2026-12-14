using System;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Pure authorization decisions shared by the plugin's protected endpoints. The file is free
    /// of any Emby type on purpose: the verification project links it and pins the rules.
    ///
    /// The rules are deliberately fail-closed. A missing identity or a missing policy is a
    /// refusal, never a pass, and a user id that does not belong to the current request is
    /// ignored instead of being honoured.
    /// </summary>
    public static class RequestAuthorization
    {
        /// <summary>The refusal message used by every protected endpoint of the plugin.</summary>
        public const string DeniedMessage = "无权限。";

        /// <summary>The message used when the request identity cannot be determined at all.</summary>
        public const string IdentityUnavailableMessage = "无法确认当前用户身份。";

        /// <summary>The outcome of an administrator check.</summary>
        public enum AccessDecision
        {
            /// <summary>The identity is known and it is an administrator.</summary>
            Allowed,

            /// <summary>The identity is known but it is not an administrator.</summary>
            Denied,

            /// <summary>The identity or its policy could not be resolved.</summary>
            IdentityUnavailable
        }

        /// <summary>Which user an operation may act on.</summary>
        public enum UserScope
        {
            /// <summary>No identity could be resolved; the operation must not run.</summary>
            NoIdentity,

            /// <summary>The request identity owns the operation.</summary>
            CurrentUser,

            /// <summary>
            /// The request asked for somebody else. The request identity is used instead, the
            /// foreign id is ignored.
            /// </summary>
            ForeignUserIgnored
        }

        /// <summary>
        /// Decides whether an administrator-only endpoint may run. A missing identity or a
        /// missing policy is a refusal, so an unreadable user store can never widen the
        /// permissions of a request.
        /// </summary>
        public static AccessDecision EvaluateAdministrator(bool identityFound, bool policyFound,
            bool isAdministrator)
        {
            if (!identityFound || !policyFound) return AccessDecision.IdentityUnavailable;

            return isAdministrator ? AccessDecision.Allowed : AccessDecision.Denied;
        }

        /// <summary>The message shown to the client for a decision.</summary>
        public static string Describe(AccessDecision decision)
        {
            switch (decision)
            {
                case AccessDecision.Allowed:
                    return "允许。";

                case AccessDecision.Denied:
                    return DeniedMessage;

                default:
                    return IdentityUnavailableMessage;
            }
        }

        /// <summary>
        /// Resolves which user an operation may act on. The current request identity always
        /// wins: a user id that points at somebody else is ignored, never honoured.
        /// </summary>
        public static UserScope ResolveUserScope(bool identityFound, string currentUserId,
            string requestedUserId)
        {
            if (!identityFound || string.IsNullOrEmpty(currentUserId)) return UserScope.NoIdentity;

            if (string.IsNullOrEmpty(requestedUserId)) return UserScope.CurrentUser;

            return MatchesUser(currentUserId, requestedUserId)
                ? UserScope.CurrentUser
                : UserScope.ForeignUserIgnored;
        }

        /// <summary>
        /// Compares two user ids. Emby hands out the id in different shapes (with and without
        /// dashes, upper and lower case), so the comparison uses the plain hex digits only.
        /// </summary>
        public static bool MatchesUser(string currentUserId, string requestedUserId)
        {
            if (string.IsNullOrEmpty(currentUserId) || string.IsNullOrEmpty(requestedUserId))
            {
                return false;
            }

            return string.Equals(NormalizeUserId(currentUserId), NormalizeUserId(requestedUserId),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The comparable form of a user id: lower case hex digits only.</summary>
        public static string NormalizeUserId(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return string.Empty;

            var trimmed = userId.Trim();

            return trimmed.Replace("-", string.Empty)
                .Replace("{", string.Empty)
                .Replace("}", string.Empty)
                .ToLowerInvariant();
        }
    }
}
