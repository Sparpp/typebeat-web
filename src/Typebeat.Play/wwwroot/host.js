// The page side of the browser game host (see Framework/Browser/BrowserWindow.cs and BrowserGameHost.cs):
// DOM events in, window and system requests out.

// KeyboardEvent.code to osuTK.Input.Key. Physical positions, as SDL scancodes are on desktop.
const keys = (() => {
    const map = {
        ShiftLeft: 1, ShiftRight: 2, ControlLeft: 3, ControlRight: 4, AltLeft: 5, AltRight: 6, MetaLeft: 7, MetaRight: 8, OSLeft: 7, OSRight: 8, ContextMenu: 9,
        ArrowUp: 45, ArrowDown: 46, ArrowLeft: 47, ArrowRight: 48, Enter: 49, Escape: 50, Space: 51, Tab: 52, Backspace: 53,
        Insert: 54, Delete: 55, PageUp: 56, PageDown: 57, Home: 58, End: 59, CapsLock: 60, ScrollLock: 61, PrintScreen: 62, Pause: 63, NumLock: 64,
        NumpadDivide: 77, NumpadMultiply: 78, NumpadSubtract: 79, NumpadAdd: 80, NumpadDecimal: 81, NumpadEnter: 82,
        Backquote: 119, Minus: 120, Equal: 121, BracketLeft: 122, BracketRight: 123, Semicolon: 124, Quote: 125, Comma: 126, Period: 127, Slash: 128, Backslash: 129, IntlBackslash: 130,
        AudioVolumeMute: 256, MediaPlayPause: 257, MediaStop: 258, AudioVolumeUp: 259, AudioVolumeDown: 260, MediaTrackPrevious: 261, MediaTrackNext: 262,
    };
    for (let i = 1; i <= 24; i++) map['F' + i] = 9 + i;
    for (let i = 0; i <= 9; i++) {
        map['Numpad' + i] = 67 + i;
        map['Digit' + i] = 109 + i;
    }
    for (let i = 0; i < 26; i++) map['Key' + String.fromCharCode(65 + i)] = 83 + i;
    return map;
})();

const isMac = navigator.platform.startsWith('Mac');

// The letter of a key: the one it types where that is a Latin one, else the one at its place on a US keyboard.
function letterOf(event) {
    return /^[a-z]$/i.test(event.key) ? event.key.toLowerCase() : event.code.startsWith('Key') ? event.code[3].toLowerCase() : '';
}

// Keys the browser keeps: reloading, developer tools, fullscreen and the clipboard shortcuts (whose
// paste event carries the text the game reads).
function browserKeeps(event) {
    if (['F5', 'F11', 'F12'].includes(event.code)) return true;
    if (event.shiftKey && event.code === 'Insert') return true; // pastes as well
    const command = event.ctrlKey || event.metaKey;
    if (!command) return false;
    const letter = letterOf(event);
    if (['r', 'w', 't', 'n', 'q', 'l', 'v', 'c', 'x'].includes(letter)) return true;
    return event.shiftKey && ['i', 'j', 'c'].includes(letter);
}

// What a US keyboard types, which is what the game takes every keyboard for until the page says otherwise.
const usKeys = (() => {
    const map = new Map(Object.entries({
        Backquote: '`', Minus: '-', Equal: '=', BracketLeft: '[', BracketRight: ']', Backslash: '\\', IntlBackslash: '\\', Semicolon: ';', Quote: "'", Comma: ',', Period: '.', Slash: '/',
    }));
    for (let i = 0; i <= 9; i++) map.set('Digit' + i, String(i));
    for (let i = 0; i < 26; i++) map.set('Key' + String.fromCharCode(65 + i), String.fromCharCode(97 + i));
    return map;
})();

// The letters which a French and a German keyboard have in other places. One of them tells the others.
const movedLetters = [{ KeyQ: 'a', KeyA: 'q', KeyW: 'z', KeyZ: 'w' }, { KeyY: 'z', KeyZ: 'y' }];

export function createHost(canvas, { window: win, clipboard, files, software = false }) {
    let textActive = false;
    let composing = false;
    let locked = false;
    let inputMethods = true; // whether the game wants what an input method makes of the keys, or the keys as they are
    let inputMethodSeen = false;
    let composedKey = null;

    // A hidden text field receives typed text and IME compositions, so the OS keyboard layout,
    // dead keys, input methods and on-screen keyboards all work as they do for any web page.
    const field = document.createElement('input');
    field.type = 'text';
    field.setAttribute('autocomplete', 'off');
    field.setAttribute('autocorrect', 'off');
    field.setAttribute('autocapitalize', 'off');
    field.setAttribute('spellcheck', 'false');
    field.setAttribute('aria-hidden', 'true');
    field.className = 'text-input';
    document.body.append(field);

    // Cap backing pixels on extreme HiDPI displays (4K/3x) and software WebGL renderers so
    // fragment-bound blur/masking shaders don't stall low-end GPUs, while keeping crisp 1440p+.
    const maxPixels = software ? 1280 * 720 : 2560 * 1440;
    const scale = (cssW = canvas.clientWidth, cssH = canvas.clientHeight) => {
        const dpr = software ? 1 : Math.min(window.devicePixelRatio || 1, 2);
        const area = Math.max(1, cssW * cssH);
        const cap = Math.sqrt(maxPixels / area);
        return Math.min(dpr, Math.max(1, cap));
    };

    let cachedRect = null;
    const invalidateRect = () => { cachedRect = null; };
    const getRect = () => cachedRect ?? (cachedRect = canvas.getBoundingClientRect());
    window.addEventListener('resize', invalidateRect, { passive: true });
    window.addEventListener('scroll', invalidateRect, { passive: true, capture: true });
    document.addEventListener('fullscreenchange', invalidateRect);
    if (typeof ResizeObserver !== 'undefined') new ResizeObserver(invalidateRect).observe(canvas);

    const point = event => {
        const rect = getRect();
        return [(event.clientX - rect.left) * canvas.width / rect.width, (event.clientY - rect.top) * canvas.height / rect.height];
    };

    // Site controls own their input, even while a game screen
    // (e.g. song select) has requested text entry or an IME composition. So does an open panel of theirs, wherever the focus is.
    const ownsInput = () => !document.querySelector('.site-nav :focus, .site-nav [data-notif].is-open, .site-nav [data-user-menu][open]')
        && document.getElementById('loading')?.hidden;
    const focusField = () => {
        if (textActive && ownsInput()) field.focus({ preventScroll: true });
    };
    // Keyboard. A key let go while another window or the browser's own controls have the focus (Alt+Tab, say) sends
    // no keyup here, so every held key is let go as the focus leaves, as SDL does on desktop.
    const held = new Set();
    const releaseKeys = () => {
        for (const code of held) win.KeyEvent(code, false);
        held.clear();
    };

    // Tells the game what the player's keys type, for its shortcuts, which go by the letters on the keys.
    const typed = new Map(usKeys);
    const learn = entries => {
        const news = entries.filter(([code, text]) => keys[code] && typed.get(code) !== text);
        if (!news.length) return;
        for (const [code, text] of news) typed.set(code, text);
        win.Keymap(news.map(([code]) => keys[code]), news.map(([, text]) => text));
    };
    // Only Chromium says it at once. Elsewhere, and when the player changes the layout, a key tells it by what it types.
    navigator.keyboard?.getLayoutMap?.().then(map => learn([...map])).catch(() => { });

    function key(event, down) {
        if (down && !ownsInput()) return;
        const code = keys[event.code];
        if (code) {
            if (down && usKeys.has(event.code) && /^[a-z]$/i.test(event.key) && !event.altKey && !event.metaKey && !event.getModifierState('AltGraph')) {
                const letter = event.key.toLowerCase();
                learn(Object.entries(movedLetters.find(letters => letters[event.code] === letter) ?? { [event.code]: letter }));
            }
            if (down) held.add(code);
            else held.delete(code);
            win.KeyEvent(code, down);
            // macOS sends no keyup for a key let go while Command is down, so the game sees it let go at once.
            if (isMac && down && event.metaKey && !['Meta', 'Shift', 'Control', 'Alt'].includes(event.key)) {
                held.delete(code);
                win.KeyEvent(code, false);
            }
            if (!down && event.key === 'Meta') releaseKeys();
        }
        composedKey = down ? event : null;
        if (event.getModifierState) win.CapsLock(event.getModifierState('CapsLock'));

        if (!down || browserKeeps(event)) return;

        // With text input active, keys that produce text go on to the text field.
        const producesText = !event.ctrlKey && !event.metaKey && (event.key.length === 1 || event.key === 'Dead' || event.key === 'Process' || event.isComposing);
        if (textActive && (producesText || composing)) return;

        event.preventDefault();
    }

    window.addEventListener('keydown', event => key(event, true), { capture: true });
    window.addEventListener('keyup', event => key(event, false), { capture: true });

    field.addEventListener('input', event => {
        if (composing || event.isComposing) return;
        if (event.data && (event.inputType === 'insertText' || event.inputType === 'insertReplacementText' || event.inputType === 'insertFromPaste'))
            win.Text(event.data);
        field.value = '';
    });
    // A play is typed as the keys are, so an input method that takes them is to be switched off, as on desktop. Browsers do
    // that for a password field only, which the field becomes once there is one. An accent waiting for its letter is none.
    function switchInputMethodOff() {
        inputMethodSeen = true;
        composing = false;
        const taken = composedKey;
        setFieldType();
        if (taken && usKeys.has(taken.code) && taken.code.startsWith('Key'))
            win.Text(taken.getModifierState('CapsLock') !== taken.shiftKey ? typed.get(taken.code).toUpperCase() : typed.get(taken.code));
    }
    function setFieldType() {
        const type = inputMethodSeen && !inputMethods ? 'password' : 'text';
        if (field.type === type) return;
        field.blur();
        field.value = '';
        field.type = type;
        // The one kind of password that password managers leave alone.
        field.setAttribute('autocomplete', type === 'password' ? 'one-time-code' : 'off');
        focusField();
    }

    let compositionStarted = false;
    field.addEventListener('compositionstart', () => {
        composing = true;
        compositionStarted = false;
    });
    field.addEventListener('compositionupdate', event => {
        if (!composing) return;
        const text = event.data ?? '';
        // The signs of accents from U+02B0 on (a caron, a Mac's circumflex) are letters to Unicode.
        if (!inputMethods && !compositionStarted && /^(?![\u02B0-\u02FF])\p{L}/u.test(text)) {
            switchInputMethodOff();
            return;
        }
        compositionStarted ||= text !== '';
        win.Composition(text, text.length, 0);
    });
    field.addEventListener('compositionend', event => {
        if (!composing) return;
        composing = false;
        win.Composition('', 0, 0);
        if (event.data) win.Text(event.data);
        field.value = '';
    });
    field.addEventListener('blur', () => {
        if (textActive) setTimeout(focusField, 0);
    });

    document.addEventListener('paste', event => {
        if (!ownsInput()) return;
        const text = event.clipboardData?.getData('text/plain');
        if (text != null) clipboard.Pasted(text);
    });

    // The first button pressed comes as a pointerdown and the last one let go as a pointerup, those in between as moves.
    // The browser is told that each was used here: otherwise it takes the mouse's back button too and leaves the page.
    const buttonMasks = [1, 4, 2, 8, 16]; // in the order of MouseEvent.button
    let pressed = 0;
    const setButtons = event => {
        const changed = pressed ^ event.buttons;
        pressed = event.buttons;
        for (const [button, mask] of buttonMasks.entries())
            if (changed & mask) win.Button(button, !!(pressed & mask));
        if (changed) event.preventDefault();
    };

    // Pointer: the mouse as a mouse, fingers as touches.
    const touches = new Map();
    canvas.addEventListener('pointermove', event => {
        if (event.pointerType === 'touch') {
            const index = touches.get(event.pointerId);
            if (index !== undefined) win.TouchEvent(index, ...point(event), true);
            return;
        }
        if (locked) win.MouseMoveBy(event.movementX * scale(), event.movementY * scale());
        else win.MouseMoveTo(...point(event));
        if (pressed) setButtons(event);
    });
    canvas.addEventListener('pointerdown', event => {
        try { canvas.setPointerCapture?.(event.pointerId); } catch { }
        canvas.focus({ preventScroll: true });
        focusField();
        if (event.pointerType === 'touch') {
            let index = 0;
            const used = new Set(touches.values());
            while (used.has(index)) index++;
            if (index > 9) return;
            touches.set(event.pointerId, index);
            win.TouchEvent(index, ...point(event), true);
            return;
        }
        win.MouseMoveTo(...point(event));
        setButtons(event);
        event.preventDefault();
    });
    const release = event => {
        if (event.pointerType === 'touch') {
            const index = touches.get(event.pointerId);
            if (index === undefined) return;
            touches.delete(event.pointerId);
            win.TouchEvent(index, ...point(event), false);
            return;
        }
        setButtons(event);
    };
    canvas.addEventListener('pointerup', release);
    canvas.addEventListener('pointercancel', release);
    canvas.addEventListener('pointerenter', () => win.PointerInside(true));
    canvas.addEventListener('pointerleave', () => win.PointerInside(false));
    canvas.addEventListener('contextmenu', event => event.preventDefault());
    canvas.addEventListener('wheel', event => {
        event.preventDefault();
        const unit = event.deltaMode === 1 ? 1 / 3 : event.deltaMode === 2 ? 1 : 1 / 100;
        win.Wheel(-event.deltaX * unit, -event.deltaY * unit, event.deltaMode === 0);
    }, { passive: false });

    document.addEventListener('pointerlockchange', () => { locked = document.pointerLockElement === canvas; });
    document.addEventListener('fullscreenchange', () => {
        win.FullscreenChanged(!!document.fullscreenElement);
        // Escape ends full screen, and the game, whose pause key it is, never hears of it. Chrome and Edge hand it over as
        // long as full screen lasts, and end that when it is held down. Other browsers cannot, and one may refuse.
        if (document.fullscreenElement) navigator.keyboard?.lock?.(['Escape']).catch(() => { });
        else navigator.keyboard?.unlock?.();
        if (document.getElementById('loading').hidden) {
            canvas.focus({ preventScroll: true });
            focusField();
        }
    });

    window.addEventListener('focus', () => win.Focus(true));
    window.addEventListener('blur', () => {
        releaseKeys();
        win.Focus(false);
    });

    // Files from the player's computer are written into the runtime's file system and handed over as paths.
    const store = async file => files.Store(file.name, new Uint8Array(await file.arrayBuffer()));

    canvas.addEventListener('dragover', event => {
        event.preventDefault();
        if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
    });
    canvas.addEventListener('drop', async event => {
        event.preventDefault();
        for (const file of event.dataTransfer?.files ?? []) {
            try {
                win.Dropped(await store(file));
            } catch (error) {
                console.error(`Could not read ${file.name}`, error);
            }
        }
    });

    const picker = document.createElement('input');
    picker.type = 'file';
    picker.hidden = true;
    document.body.append(picker);

    const imports = {
        isMac: () => isMac,
        setTitle: title => { document.title = title; },
        setCursor: visible => { canvas.style.cursor = visible ? 'default' : 'none'; },
        startTextInput: (allowIme, numerical) => {
            textActive = true;
            inputMethods = allowIme;
            field.inputMode = numerical ? 'numeric' : 'text';
            setFieldType();
            focusField();
        },
        stopTextInput: () => {
            textActive = false;
            composing = false;
            field.blur();
            field.value = '';
        },
        setTextInputRect: (x, y, width, height) => {
            const bounds = getRect();
            field.style.left = `${bounds.left + x}px`;
            field.style.top = `${bounds.top + y + height}px`;
        },
        resetIme: () => {
            field.blur();
            field.value = '';
            focusField();
        },
        setFullscreen: fullscreen => {
            if (fullscreen && !document.fullscreenElement) document.documentElement.requestFullscreen?.().catch(() => {});
            else if (!fullscreen && document.fullscreenElement) document.exitFullscreen?.().catch(() => {});
        },
        pointerLock: lock => {
            if (lock) canvas.requestPointerLock?.()?.catch?.(() => {});
            else if (document.pointerLockElement === canvas) document.exitPointerLock();
        },
        openUrl: url => {
            try {
                const target = new URL(url, location.href);
                if (target.protocol === 'http:' || target.protocol === 'https:') window.open(target.href, '_blank', 'noopener');
            } catch { }
        },
        download: (name, view) => {
            const blob = new Blob([view.slice()]);
            const link = document.createElement('a');
            link.href = URL.createObjectURL(blob);
            link.download = name;
            link.click();
            setTimeout(() => URL.revokeObjectURL(link.href), 10000);
        },
        writeClipboard: text => { navigator.clipboard?.writeText(text).catch(() => {}); },
        // Decode with the browser codec. Bound the readback before allocating the
        // canvas and return dimensions and tightly packed RGBA in a single transfer.
        decodeImage: async (encoded, maxSize) => {
            const bitmap = await createImageBitmap(new Blob([encoded]));
            try {
                const { width, height } = bitmap;
                if (!width || !height || width > maxSize || height > maxSize || width * height > 8388608)
                    throw new Error('Invalid online image dimensions');
                const surface = document.createElement('canvas');
                surface.width = width;
                surface.height = height;
                const ctx = surface.getContext('2d', { willReadFrequently: true });
                ctx.drawImage(bitmap, 0, 0);
                const result = new Uint8Array(8 + width * height * 4);
                new Uint32Array(result.buffer, 0, 2).set([width, height]);
                result.set(ctx.getImageData(0, 0, width, height).data, 8);
                return { pixels: result };
            } finally {
                bitmap.close();
            }
        },
        // A request the game makes synchronously (see BrowserNet.Send). The page waits for it.
        requestSync: (method, url, headers, body) => {
            const xhr = new XMLHttpRequest();
            xhr.open(method, url, false);
            // Bytes come back unchanged as the low byte of each character.
            xhr.overrideMimeType('text/plain; charset=x-user-defined');
            for (let i = 0; i + 1 < headers.length; i += 2) {
                try { xhr.setRequestHeader(headers[i], headers[i + 1]); } catch { }
            }
            try {
                xhr.send(body && body.length ? new Uint8Array(body) : null);
            } catch (error) {
                return { status: 0, error: String(error), headers: '', body: new Uint8Array(0) };
            }
            const text = xhr.responseText;
            const bytes = new Uint8Array(text.length);
            for (let i = 0; i < text.length; i++) bytes[i] = text.charCodeAt(i) & 0xff;
            return { status: xhr.status, headers: xhr.getAllResponseHeaders(), body: bytes };
        },

        pickFiles: (request, accept, multiple) => {
            picker.accept = accept;
            picker.multiple = multiple;
            picker.value = '';
            let answered = false;
            const answer = paths => {
                if (answered) return;
                answered = true;
                files.Picked(request, paths);
            };
            picker.onchange = async () => {
                const paths = [];
                for (const file of picker.files ?? []) {
                    try {
                        paths.push(await store(file));
                    } catch (error) {
                        console.error(`Could not read ${file.name}`, error);
                    }
                }
                answer(paths);
            };
            picker.oncancel = () => answer([]);
            picker.click();
        },
    };

    return {
        imports,
        scale,
    };
}
