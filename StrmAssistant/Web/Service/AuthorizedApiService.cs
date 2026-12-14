using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using StrmAssistant.Common;
using System;

namespace StrmAssistant.Web.Service
{
    /// <summary>
    /// Base class of the plugin's endpoints that need the identity of the current request.
    ///
    /// It does not introduce a second authorization framework: the identity still comes from
    /// Emby's own <c>GetUserForRequest</c> and the permission is still "is the resolved user an
    /// administrator". What it adds is the fail-closed handling around that lookup: a request
    /// whose identity or policy cannot be resolved is refused instead of being let through, and
    /// the original exception is written to the log instead of being swallowed.
    /// </summary>
    public abstract class AuthorizedApiService : BaseApiService
    {
        /// <summary>
        /// Resolves the identity of the current request. Returns false when the identity cannot
        /// be determined; the caller must then refuse the request.
        /// </summary>
        protected bool TryResolveCurrentUser(string operation, out User user)
        {
            user = null;

            User resolved;

            try
            {
                resolved = GetUserForRequest(null);
            }
            catch (Exception e)
            {
                // The original exception is kept in the log, never swallowed.
                Logger?.ErrorException("Auth - identity lookup failed for " + operation, e);
                return false;
            }

            if (resolved is null)
            {
                Logger?.Warn("Auth - no identity for " + operation);
                return false;
            }

            user = resolved;
            return true;
        }

        /// <summary>
        /// Decides whether the current request may use an administrator-only endpoint.
        /// Fail-closed: an unknown identity, an unknown policy or a failed lookup is a refusal.
        /// </summary>
        protected RequestAuthorization.AccessDecision RequireAdministrator(string operation, out User user)
        {
            user = null;

            if (!TryResolveCurrentUser(operation, out var resolved))
            {
                return RequestAuthorization.AccessDecision.IdentityUnavailable;
            }

            user = resolved;

            var policy = resolved.Policy;

            if (policy is null)
            {
                Logger?.Warn("Auth - no policy for " + operation + ", user " + resolved.Id);
                return RequestAuthorization.AccessDecision.IdentityUnavailable;
            }

            return RequestAuthorization.EvaluateAdministrator(true, true, policy.IsAdministrator);
        }

        /// <summary>Logs a refused request and returns the message shown to the client.</summary>
        protected string Refuse(string operation, RequestAuthorization.AccessDecision decision)
        {
            var message = RequestAuthorization.Describe(decision);

            Logger?.Warn("Auth - refused " + operation + ": " + message);

            return message;
        }
    }
}
