interface VerifiedAlreadyLinkProps {
  /** Local path to come back to once the session has been renewed. */
  returnTo: string;
}

/**
 * Shown beside every "verify your email" notice. The session keeps the
 * `email_verified` claim from its last token, so a user who confirms in
 * another tab or device still looks unverified here. Going back through
 * sign-in issues a fresh token -- without a login prompt while their
 * IdentityServer session is alive.
 *
 * Plain `<a>`, not `next/link`: the target is a Route Handler that starts the
 * OIDC flow, so it must never be prefetched or client-side navigated.
 */
export function VerifiedAlreadyLink({ returnTo }: VerifiedAlreadyLinkProps) {
  return (
    <a
      href={`/auth/signin?callbackUrl=${encodeURIComponent(returnTo)}`}
      className="font-semibold underline focus:outline-none focus:ring-2 focus:ring-primary-400"
    >
      Already confirmed? Refresh your status.
    </a>
  );
}
