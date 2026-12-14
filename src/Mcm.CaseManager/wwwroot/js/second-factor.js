// The second-factor page's passkey buttons (SEC-1). The server makes the options and checks the
// browser's answer; this only passes them between the server and navigator.credentials, turning
// base64url text into bytes and back.
(function () {
    'use strict';

    function toBytes(text) {
        let s = text.replace(/-/g, '+').replace(/_/g, '/');
        while (s.length % 4) {
            s += '=';
        }
        const binary = atob(s);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) {
            bytes[i] = binary.charCodeAt(i);
        }
        return bytes.buffer;
    }

    function toText(buffer) {
        const bytes = new Uint8Array(buffer);
        let binary = '';
        for (let i = 0; i < bytes.length; i++) {
            binary += String.fromCharCode(bytes[i]);
        }
        return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    }

    // The server's JSON can hold nulls for options it leaves unset; browsers refuse those.
    function clean(value) {
        if (Array.isArray(value)) {
            return value.map(clean);
        }
        if (value && typeof value === 'object') {
            const result = {};
            for (const [key, v] of Object.entries(value)) {
                if (v !== null && v !== undefined) {
                    result[key] = clean(v);
                }
            }
            return result;
        }
        return value;
    }

    function token() {
        const input = document.querySelector('#second-factor-token input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    async function post(url, body) {
        const response = await fetch(url, {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(body || {})
        });
        let data = null;
        try {
            data = await response.json();
        } catch {
            data = null;
        }
        if (data && data.redirect) {
            window.location.assign(data.redirect);
            return null;
        }
        if (!response.ok) {
            throw new Error((data && data.message) || 'Something went wrong. Try again.');
        }
        return data;
    }

    function show(text) {
        const message = document.getElementById('passkey-message');
        if (message) {
            message.textContent = text;
            message.hidden = !text;
        }
    }

    function cancelledText(error) {
        // The person closed the browser's passkey window, or it timed out.
        return error && error.name === 'NotAllowedError'
            ? 'The passkey step was cancelled or timed out. Try again.'
            : (error && error.message) || 'Something went wrong. Try again.';
    }

    async function register(button) {
        show('');
        button.disabled = true;
        try {
            const options = await post('sign-in/second-factor/passkey/register-options');
            if (!options) {
                return;
            }
            const publicKey = clean(options);
            publicKey.challenge = toBytes(options.challenge);
            publicKey.user.id = toBytes(options.user.id);
            publicKey.excludeCredentials = (options.excludeCredentials || []).map(c => ({ ...clean(c), id: toBytes(c.id) }));
            const credential = await navigator.credentials.create({ publicKey });
            const nameInput = document.getElementById('passkey-name');
            await post('sign-in/second-factor/passkey/register', {
                name: nameInput ? nameInput.value : '',
                credential: {
                    id: credential.id,
                    rawId: toText(credential.rawId),
                    type: credential.type,
                    clientExtensionResults: credential.getClientExtensionResults(),
                    response: {
                        attestationObject: toText(credential.response.attestationObject),
                        clientDataJSON: toText(credential.response.clientDataJSON),
                        transports: credential.response.getTransports ? credential.response.getTransports() : []
                    }
                }
            });
        } catch (error) {
            show(cancelledText(error));
        } finally {
            button.disabled = false;
        }
    }

    async function verify(button) {
        show('');
        button.disabled = true;
        try {
            const options = await post('sign-in/second-factor/passkey/options');
            if (!options) {
                return;
            }
            const publicKey = clean(options);
            publicKey.challenge = toBytes(options.challenge);
            publicKey.allowCredentials = (options.allowCredentials || []).map(c => ({ ...clean(c), id: toBytes(c.id) }));
            const credential = await navigator.credentials.get({ publicKey });
            await post('sign-in/second-factor/passkey', {
                id: credential.id,
                rawId: toText(credential.rawId),
                type: credential.type,
                clientExtensionResults: credential.getClientExtensionResults(),
                response: {
                    authenticatorData: toText(credential.response.authenticatorData),
                    clientDataJSON: toText(credential.response.clientDataJSON),
                    signature: toText(credential.response.signature),
                    userHandle: credential.response.userHandle ? toText(credential.response.userHandle) : null
                }
            });
        } catch (error) {
            show(cancelledText(error));
        } finally {
            button.disabled = false;
        }
    }

    function init() {
        const supported = !!(window.PublicKeyCredential && navigator.credentials);
        document.querySelectorAll('[data-passkey]').forEach(button => {
            if (button.dataset.bound) {
                return;
            }
            button.dataset.bound = '1';
            if (!supported) {
                button.disabled = true;
                show('This browser can\'t use passkeys. Use an authenticator app instead.');
                return;
            }
            button.addEventListener('click', () => button.dataset.passkey === 'register' ? register(button) : verify(button));
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
    // Blazor's enhanced navigation swaps pages without loading scripts again.
    if (window.Blazor && window.Blazor.addEventListener) {
        window.Blazor.addEventListener('enhancedload', init);
    }
})();
