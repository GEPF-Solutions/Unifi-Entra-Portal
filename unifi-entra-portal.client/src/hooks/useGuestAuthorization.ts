import { useCallback, useEffect, useState } from 'react';
import { readAuthorizationErrorCode, type AuthorizationErrorCode } from '../utils/authorizationError';

export type GuestAuthorizationStatus = 'idle' | 'authorizing' | 'authorized' | 'error';

interface UseGuestAuthorizationResult {
    status: GuestAuthorizationStatus;
    /** Why the last attempt failed. Set once `status` is 'error'. */
    errorCode: AuthorizationErrorCode | null;
    /** Runs the authorization again, e.g. from the error screen's "Try again" button. */
    retry: () => void;
}

/**
 * Once the user is signed in and a client MAC address from the UniFi
 * redirect is known, calls the backend to authorize that device on the
 * UniFi network. The backend call is idempotent (re-authorizing an already
 * authorized MAC is harmless), so this intentionally does not guard against
 * running more than once — that guard would fight React StrictMode's
 * mount/cleanup/remount cycle in development: a "has run" ref set on the
 * first mount would suppress the effect on remount, while the first run's
 * own `cancelled` flag (set true by the synthetic cleanup) would suppress
 * its state update, leaving the status stuck on "authorizing" forever.
 * `retry` re-runs the same effect by bumping an attempt counter in its deps.
 */
export function useGuestAuthorization(isAuthenticated: boolean, macAddress: string | null): UseGuestAuthorizationResult {
    const [status, setStatus] = useState<GuestAuthorizationStatus>('idle');
    const [errorCode, setErrorCode] = useState<AuthorizationErrorCode | null>(null);
    const [attempt, setAttempt] = useState(0);

    useEffect(() => {
        if (!isAuthenticated || !macAddress) {
            return;
        }

        const mac = macAddress;
        let cancelled = false;

        /** Sends the authorize request and records the outcome, unless the effect was cleaned up meanwhile. */
        async function authorize() {
            setErrorCode(null);
            setStatus('authorizing');
            try {
                const response = await fetch(`/api/portal/authorize?mac=${encodeURIComponent(mac)}`, { method: 'POST' });
                if (cancelled) {
                    return;
                }

                if (response.ok) {
                    setStatus('authorized');
                    return;
                }

                const code = await readAuthorizationErrorCode(response);
                if (!cancelled) {
                    setErrorCode(code);
                    setStatus('error');
                }
            } catch {
                if (!cancelled) {
                    setErrorCode('unknown');
                    setStatus('error');
                }
            }
        }

        authorize();

        return () => {
            cancelled = true;
        };
    }, [isAuthenticated, macAddress, attempt]);

    const retry = useCallback(() => {
        setAttempt((previous) => previous + 1);
    }, []);

    return { status, errorCode, retry };
}
