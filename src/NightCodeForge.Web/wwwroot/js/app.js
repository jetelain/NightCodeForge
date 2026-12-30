/**
 * NightCodeForge Client-Side Runtime Utilities
 * Handles chat auto-scrolling, transcript tracking, and DOM observations.
 */
window.NightCodeForge = window.NightCodeForge || {};

(function () {
    const activeScrollStates = new Map();

    /**
     * Scrolls the container to the very bottom.
     * @param {string} elementId - The ID of the scrollable container.
     * @param {boolean} [force=true] - Whether to re-engage auto-scrolling if user was scrolled up.
     * @param {boolean} [smooth=false] - Whether to smoothly animate the scroll.
     */
    window.NightCodeForge.scrollToBottom = function (elementId, force = true, smooth = false) {
        const state = activeScrollStates.get(elementId);
        const el = document.getElementById(elementId) || (state ? state.el : null);
        const sc = state ? state.scrollContainer : el;
        if (!sc) return;

        if (state && force) {
            state.userScrolledUp = false;
            if (state.scrollBtn) {
                state.scrollBtn.style.display = 'none';
            }
            if (el) {
                const thinkEls = el.querySelectorAll('.think-content');
                for (let i = 0; i < thinkEls.length; i++) {
                    const t = thinkEls[i];
                    t._userScrolledUp = false;
                    if (smooth && typeof t.scrollTo === 'function') {
                        t.scrollTo({ top: t.scrollHeight, behavior: 'smooth' });
                    } else {
                        t.scrollTop = t.scrollHeight;
                    }
                }
            }
        }

        requestAnimationFrame(() => {
            if (smooth && typeof sc.scrollTo === 'function') {
                sc.scrollTo({ top: sc.scrollHeight, behavior: 'smooth' });
            } else {
                sc.scrollTop = sc.scrollHeight;
            }
        });
    };

    /**
     * Initializes smart auto-scrolling on a chat transcript or stage execution container.
     * - Keeps the viewport pinned to bottom when new streaming chunks, thinking traces, or messages arrive.
     * - Pin active mutating reasoning traces (.think-content) to bottom as deliberation tokens stream in.
     * - Pauses auto-scroll if the user scrolls up to read history (both at container level and per thinking box).
     * - Displays an optional floating 'scroll to bottom' button when user is scrolled up or when auto-scroll is off.
     * - Resumes auto-scrolling when user returns to bottom or clicks the button.
     *
     * @param {string} elementId - The ID of the container (e.g. 'chatMessagesContainer' or 'stageConversationContainer')
     * @param {string} [scrollBtnId] - Optional ID of floating scroll-to-bottom button
     * @param {object} [options] - Optional settings, e.g. { scrollContainerSelector: '.forge-main-content', autoScrollOnByDefault: false }
     */
    window.NightCodeForge.initAutoScroll = function (elementId, scrollBtnId, options) {
        const el = document.getElementById(elementId);
        if (!el) return;

        // Clean up any previous state attached to this element
        window.NightCodeForge.disposeAutoScroll(elementId);

        // Discover scroll container (either specified by selector, self if scrollable, or nearest scrollable ancestor)
        let scrollContainer = null;
        if (options && options.scrollContainerSelector) {
            scrollContainer = document.querySelector(options.scrollContainerSelector);
        }
        if (!scrollContainer) {
            try {
                let parent = el;
                while (parent && parent !== document.body && parent !== document.documentElement) {
                    const style = window.getComputedStyle ? window.getComputedStyle(parent) : null;
                    if (style && (style.overflowY === 'auto' || style.overflowY === 'scroll')) {
                        scrollContainer = parent;
                        break;
                    }
                    parent = parent.parentElement;
                }
            } catch (_) {
                // Fallback for non-browser or test environments
            }
        }
        if (!scrollContainer) {
            scrollContainer = el;
        }

        const autoScrollOnByDefault = (options && options.autoScrollOnByDefault !== undefined)
            ? Boolean(options.autoScrollOnByDefault)
            : true;

        const scrollBtn = scrollBtnId ? document.getElementById(scrollBtnId) : null;
        const state = {
            el: el,
            scrollContainer: scrollContainer,
            scrollBtnId: scrollBtnId,
            scrollBtn: scrollBtn,
            autoScrollOnByDefault: autoScrollOnByDefault,
            userScrolledUp: !autoScrollOnByDefault,
            rafPending: false,
            mutatedThinkEls: new Set(),
            observer: null,
            resizeObserver: null,
            scrollHandler: null,
            thinkScrollHandler: null,
            btnHandler: null,
            toggleHandler: null,
            updateScrollBtn: null
        };

        const threshold = 100; // px threshold from bottom to consider container "at bottom"
        const thinkThreshold = 40; // px threshold from bottom inside .think-content

        const updateScrollBtn = () => {
            if (!state.scrollBtn && state.scrollBtnId) {
                state.scrollBtn = document.getElementById(state.scrollBtnId);
                if (state.scrollBtn && !state.btnHandler) {
                    state.btnHandler = (e) => {
                        e.preventDefault();
                        window.NightCodeForge.scrollToBottom(elementId, true, true);
                    };
                    state.scrollBtn.addEventListener('click', state.btnHandler);
                }
            }
            if (!state.scrollBtn) return;
            const sc = state.scrollContainer;
            const isScrollable = sc.scrollHeight > sc.clientHeight + threshold;
            if (state.userScrolledUp && isScrollable) {
                state.scrollBtn.style.display = 'flex';
            } else {
                state.scrollBtn.style.display = 'none';
            }
        };
        state.updateScrollBtn = updateScrollBtn;

        const scheduleRafUpdate = () => {
            if (state.rafPending) return;
            state.rafPending = true;
            requestAnimationFrame(() => {
                state.rafPending = false;
                if (!state.userScrolledUp) {
                    state.scrollContainer.scrollTop = state.scrollContainer.scrollHeight;

                    state.mutatedThinkEls.forEach(thinkEl => {
                        if (!thinkEl._userScrolledUp) {
                            thinkEl.scrollTop = thinkEl.scrollHeight;
                        }
                    });
                }
                state.mutatedThinkEls.clear();
                updateScrollBtn();
            });
        };

        state.scrollHandler = () => {
            const sc = state.scrollContainer;
            const distanceFromBottom = sc.scrollHeight - sc.scrollTop - sc.clientHeight;
            state.userScrolledUp = (distanceFromBottom > threshold);
            updateScrollBtn();
        };

        state.scrollContainer.addEventListener('scroll', state.scrollHandler, { passive: true });

        // Capturing scroll delegation on el to observe .think-content without leaking listeners
        state.thinkScrollHandler = (e) => {
            const target = e.target;
            if (target && target.classList && target.classList.contains('think-content')) {
                const distanceFromBottom = target.scrollHeight - target.scrollTop - target.clientHeight;
                target._userScrolledUp = (distanceFromBottom > thinkThreshold);
            }
        };
        el.addEventListener('scroll', state.thinkScrollHandler, { capture: true, passive: true });

        // When user toggles a <details> (reasoning trace or tool trace), keep scroll position pinned if at bottom
        state.toggleHandler = () => {
            if (!state.userScrolledUp) {
                scheduleRafUpdate();
            } else {
                updateScrollBtn();
            }
        };
        el.addEventListener('toggle', state.toggleHandler, true);

        if (scrollBtn) {
            state.btnHandler = (e) => {
                e.preventDefault();
                window.NightCodeForge.scrollToBottom(elementId, true, true);
            };
            scrollBtn.addEventListener('click', state.btnHandler);
        }

        // MutationObserver watches for DOM updates (tokens streaming in, new messages added)
        state.observer = new MutationObserver((mutations) => {
            for (let i = 0; i < mutations.length; i++) {
                let node = mutations[i].target;
                if (node) {
                    if (node.nodeType === 3) { // Node.TEXT_NODE
                        node = node.parentElement;
                    }
                    if (node && node.closest) {
                        const thinkEl = node.closest('.think-content');
                        if (thinkEl) {
                            state.mutatedThinkEls.add(thinkEl);
                        }
                    }
                }
            }

            // Also check for active live streaming thinking containers
            const activeLiveThinks = el.querySelectorAll('.turn-live-thinking .think-content, .chat-bubble.streaming .think-content, .streaming-message .think-content');
            for (let j = 0; j < activeLiveThinks.length; j++) {
                state.mutatedThinkEls.add(activeLiveThinks[j]);
            }

            scheduleRafUpdate();
        });

        state.observer.observe(el, {
            childList: true,
            subtree: true,
            characterData: true,
            attributes: true,
            attributeFilter: ['open', 'style', 'class']
        });

        // ResizeObserver catches container/window resizing or dynamic reflows
        if (window.ResizeObserver) {
            state.resizeObserver = new ResizeObserver(() => {
                if (!state.userScrolledUp) {
                    scheduleRafUpdate();
                } else {
                    updateScrollBtn();
                }
            });
            state.resizeObserver.observe(el);
            if (state.scrollContainer !== el) {
                state.resizeObserver.observe(state.scrollContainer);
            }
        }

        activeScrollStates.set(elementId, state);

        // Initial scroll to bottom only if autoScrollOnByDefault is true
        requestAnimationFrame(() => {
            if (autoScrollOnByDefault && state.scrollContainer) {
                state.scrollContainer.scrollTop = state.scrollContainer.scrollHeight;
            }
            updateScrollBtn();
        });
    };

    /**
     * Resets or pauses auto-scrolling on a container without forcing a jump unless requested.
     * @param {string} elementId - The container element ID.
     * @param {boolean} [enabled=false] - Whether auto-scrolling is enabled.
     */
    window.NightCodeForge.resetAutoScroll = function (elementId, enabled = false) {
        const state = activeScrollStates.get(elementId);
        if (!state) return;

        state.userScrolledUp = !enabled;
        requestAnimationFrame(() => {
            if (enabled && state.scrollContainer) {
                state.scrollContainer.scrollTop = state.scrollContainer.scrollHeight;
            }
            if (state.updateScrollBtn) {
                state.updateScrollBtn();
            }
        });
    };

    /**
     * Disposes and unbinds all observers and event listeners for a container.
     * @param {string} elementId
     */
    window.NightCodeForge.disposeAutoScroll = function (elementId) {
        if (!activeScrollStates.has(elementId)) return;
        const state = activeScrollStates.get(elementId);
        const el = document.getElementById(elementId) || state.el;

        state.rafPending = false;
        state.mutatedThinkEls.clear();

        if (state.observer) {
            state.observer.disconnect();
            state.observer = null;
        }
        if (state.resizeObserver) {
            state.resizeObserver.disconnect();
            state.resizeObserver = null;
        }
        if (state.scrollContainer && state.scrollHandler) {
            state.scrollContainer.removeEventListener('scroll', state.scrollHandler);
        }
        if (el && state.thinkScrollHandler) {
            el.removeEventListener('scroll', state.thinkScrollHandler, { capture: true });
        }
        if (el && state.toggleHandler) {
            el.removeEventListener('toggle', state.toggleHandler, true);
        }
        if (state.scrollBtn && state.btnHandler) {
            state.scrollBtn.removeEventListener('click', state.btnHandler);
        }

        activeScrollStates.delete(elementId);
    };

    /**
     * Downloads plain text content as a file in the browser.
     * @param {string} filename
     * @param {string} content
     */
    window.NightCodeForge.downloadTextFile = function (filename, content) {
        const blob = new Blob([content], { type: 'text/plain;charset=utf-8;' });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = filename;
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
        URL.revokeObjectURL(url);
    };

    /**
     * Scrolls an element into view and keeps it highlighted (deep-link support).
     * @param {string} elementId
     */
    window.NightCodeForge.scrollToElement = function (elementId) {
        const el = document.getElementById(elementId);
        if (!el) return;
        el.scrollIntoView({ behavior: 'smooth', block: 'center' });
    };

    /**
     * Scrolls a target code line element into view while respecting prefers-reduced-motion.
     * @param {string} elementId
     */
    window.NightCodeForge.scrollCodeLineIntoView = function (elementId) {
        const el = document.getElementById(elementId);
        if (!el || typeof el.scrollIntoView !== 'function') return;

        const prefersReducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        el.scrollIntoView({
            behavior: prefersReducedMotion ? 'auto' : 'smooth',
            block: 'center',
            inline: 'nearest'
        });
    };

    /**
     * Copies text to the browser clipboard using the Clipboard API.
     * @param {string} text
     * @returns {Promise<boolean>}
     */
    window.NightCodeForge.copyTextToClipboard = async function (text) {
        if (!text || !navigator.clipboard || typeof navigator.clipboard.writeText !== 'function') {
            return false;
        }
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch (err) {
            console.warn('NightCodeForge: clipboard copy failed', err);
            return false;
        }
    };

    const STICKY_TOP_OFFSET_PX = 16;
    const VIEWPORT_BOTTOM_VISIBILITY_MARGIN_PX = 120;

    /**
     * Resets any internal vertical scroll on the target element and scrolls its top edge into view
     * within .forge-main-content only when its top edge is scrolled above the viewport or sits below the visible fold.
     * @param {string} elementId
     */
    window.NightCodeForge.scrollElementTopIntoViewIfNeeded = function (elementId) {
        const el = document.getElementById(elementId);
        if (!el) return;

        const prefersReducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        const behavior = prefersReducedMotion ? 'auto' : 'smooth';

        if (el.scrollTop > 0) {
            el.scrollTop = 0;
        }

        const elRect = el.getBoundingClientRect();

        const scrollContainer = typeof el.closest === 'function' ? el.closest('.forge-main-content') : null;
        if (!scrollContainer) {
            const effectiveWindowMargin = Math.min(VIEWPORT_BOTTOM_VISIBILITY_MARGIN_PX, window.innerHeight / 2);
            if ((elRect.top < 0 || elRect.top > window.innerHeight - effectiveWindowMargin) &&
                typeof el.scrollIntoView === 'function') {
                el.scrollIntoView({ behavior: behavior, block: 'start' });
            }
            return;
        }

        const containerRect = scrollContainer.getBoundingClientRect();
        if (containerRect.height <= 0) {
            return;
        }

        const effectiveMargin = Math.min(VIEWPORT_BOTTOM_VISIBILITY_MARGIN_PX, containerRect.height / 2);
        const isTopAboveViewport = elRect.top < containerRect.top;
        const isTopBelowFold = elRect.top > containerRect.bottom - effectiveMargin;

        if (!isTopAboveViewport && !isTopBelowFold) {
            return;
        }

        const computedScrollMarginTop = window.getComputedStyle
            ? parseFloat(window.getComputedStyle(el).scrollMarginTop)
            : NaN;
        const topOffsetPx = Number.isFinite(computedScrollMarginTop) && computedScrollMarginTop > 0
            ? computedScrollMarginTop
            : STICKY_TOP_OFFSET_PX;

        const targetTop = scrollContainer.scrollTop + (elRect.top - containerRect.top) - topOffsetPx;
        const clampedTop = Math.max(0, targetTop);
        if (typeof scrollContainer.scrollTo === 'function') {
            scrollContainer.scrollTo({ top: clampedTop, behavior: behavior });
        } else {
            scrollContainer.scrollTop = clampedTop;
        }
    };

    let foregroundHandler = null;

    /**
     * Notifies the Blazor circuit whenever a (mobile) browser tab returns to the foreground
     * so that active task status can be refreshed.
     * @param {object} dotNetRef - DotNetObjectReference exposing OnTabForegrounded().
     */
    window.NightCodeForge.registerForegroundSync = function (dotNetRef) {
        window.NightCodeForge.unregisterForegroundSync();
        foregroundHandler = function () {
            if (document.visibilityState === 'visible') {
                dotNetRef.invokeMethodAsync('OnTabForegrounded').catch(function (err) {
                    console.warn('NightCodeForge: foreground sync failed', err);
                });
            }
        };
        document.addEventListener('visibilitychange', foregroundHandler);
    };

    window.NightCodeForge.unregisterForegroundSync = function () {
        if (foregroundHandler) {
            document.removeEventListener('visibilitychange', foregroundHandler);
            foregroundHandler = null;
        }
    };

    /**
     * Persists an unsent composer draft in sessionStorage. Empty or null values remove the entry.
     * Gracefully returns false when sessionStorage is unavailable (e.g. privacy mode or quota exceeded).
     * @param {string} key
     * @param {string|null|undefined} value
     * @returns {boolean}
     */
    window.NightCodeForge.saveSessionDraft = function (key, value) {
        if (!key || typeof window.sessionStorage === 'undefined') {
            return false;
        }
        try {
            if (!value) {
                window.sessionStorage.removeItem(key);
            } else {
                window.sessionStorage.setItem(key, String(value));
            }
            return true;
        } catch (err) {
            console.warn('NightCodeForge: unable to save session draft', err);
            return false;
        }
    };

    /**
     * Loads an unsent composer draft from sessionStorage, or returns null when absent or unavailable.
     * @param {string} key
     * @returns {string|null}
     */
    window.NightCodeForge.loadSessionDraft = function (key) {
        if (!key || typeof window.sessionStorage === 'undefined') {
            return null;
        }
        try {
            return window.sessionStorage.getItem(key);
        } catch (err) {
            console.warn('NightCodeForge: unable to load session draft', err);
            return null;
        }
    };

    /**
     * Removes an unsent composer draft from sessionStorage.
     * @param {string} key
     * @returns {boolean}
     */
    window.NightCodeForge.removeSessionDraft = function (key) {
        if (!key || typeof window.sessionStorage === 'undefined') {
            return false;
        }
        try {
            window.sessionStorage.removeItem(key);
            return true;
        } catch (err) {
            console.warn('NightCodeForge: unable to remove session draft', err);
            return false;
        }
    };

    const activePasteHandlers = new Map();

    /**
     * Attaches a clipboard paste listener on a composer textarea that intercepts image items
     * and dispatches decoded base64 bytes to Blazor without interfering with normal text paste.
     * @param {string} elementId - The DOM id of the composer textarea.
     * @param {object} dotNetRef - DotNetObjectReference exposing OnClipboardImagePastedAsync(fileName, contentType, base64) and OnClipboardImageRejectedAsync(fileName, errorMessage).
     * @param {number} [maxBytes] - Maximum allowed clipboard image byte length before reading into base64.
     */
    window.NightCodeForge.initClipboardImagePaste = function (elementId, dotNetRef, maxBytes) {
        window.NightCodeForge.disposeClipboardImagePaste(elementId);
        const el = document.getElementById(elementId);
        if (!el || !dotNetRef) return;

        const effectiveMaxBytes = (typeof maxBytes === 'number' && maxBytes > 0) ? maxBytes : (10 * 1024 * 1024);

        const handler = function (e) {
            const items = e.clipboardData && e.clipboardData.items;
            if (!items || items.length === 0) return;

            for (let i = 0; i < items.length; i++) {
                const item = items[i];
                if (item && item.kind === 'file' && item.type && item.type.startsWith('image/')) {
                    const blob = item.getAsFile();
                    if (!blob) continue;

                    e.preventDefault();
                    const mimeType = blob.type || item.type || 'image/png';
                    const fileName = blob.name || ('clipboard-' + Date.now() + '.' + (mimeType.split('/')[1] || 'png'));

                    if (typeof blob.size === 'number' && blob.size > effectiveMaxBytes) {
                        const mbSize = (blob.size / (1024 * 1024)).toFixed(1);
                        const mbMax = Math.round(effectiveMaxBytes / (1024 * 1024));
                        const errorMsg = 'Pasted image (' + mbSize + ' MB) exceeds maximum allowed vision image size of ' + mbMax + ' MB.';
                        dotNetRef.invokeMethodAsync('OnClipboardImageRejectedAsync', fileName, errorMsg).catch(function (err) {
                            console.warn('NightCodeForge: clipboard image rejection callback failed', err);
                        });
                        return;
                    }

                    const reader = new FileReader();
                    reader.onload = function () {
                        const result = typeof reader.result === 'string' ? reader.result : '';
                        const commaIdx = result.indexOf(',');
                        const base64 = commaIdx >= 0 ? result.substring(commaIdx + 1) : result;
                        if (base64) {
                            dotNetRef.invokeMethodAsync('OnClipboardImagePastedAsync', fileName, mimeType, base64).catch(function (err) {
                                console.warn('NightCodeForge: clipboard image upload failed', err);
                            });
                        }
                    };
                    reader.readAsDataURL(blob);
                    return;
                }
            }
        };

        el.addEventListener('paste', handler);
        activePasteHandlers.set(elementId, { el: el, handler: handler });
    };

    window.NightCodeForge.disposeClipboardImagePaste = function (elementId) {
        const entry = activePasteHandlers.get(elementId);
        if (entry && entry.el && entry.handler) {
            entry.el.removeEventListener('paste', entry.handler);
        }
        activePasteHandlers.delete(elementId);
    };

    /**
     * Scrolls the specified target element into view (smoothly unless reduced motion is preferred),
     * falling back to scrolling the container to its bottom when the target is not present.
     * @param {string|null} targetElementId
     * @param {string} containerElementId
     */
    window.NightCodeForge.jumpToElementOrBottom = function (targetElementId, containerElementId) {
        const prefersReducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        const behavior = prefersReducedMotion ? 'auto' : 'smooth';

        if (targetElementId) {
            const target = document.getElementById(targetElementId);
            if (target && typeof target.scrollIntoView === 'function') {
                target.scrollIntoView({ behavior: behavior, block: 'center' });
                return;
            }
        }

        if (containerElementId) {
            window.NightCodeForge.scrollToBottom(containerElementId, true, !prefersReducedMotion);
        }
    };

    const CODE_ENHANCED_ATTR = 'data-ncf-code-enhanced';
    const CODE_COPY_RESET_MS = 1800;
    const CODE_COPY_LABEL = 'Copy';
    const CODE_COPIED_LABEL = '✓ Copied';
    const CODE_COPY_FAILED_LABEL = 'Copy failed';
    const LANG_CLASS_PREFIX = 'language-';

    /**
     * Extracts a safe language label from a code element's language-* CSS class.
     * @param {Element} codeEl
     * @returns {string}
     */
    function extractCodeLanguageLabel(codeEl) {
        if (!codeEl || !codeEl.classList) return '';
        for (let i = 0; i < codeEl.classList.length; i++) {
            const cls = codeEl.classList[i];
            if (cls && cls.startsWith(LANG_CLASS_PREFIX) && cls.length > LANG_CLASS_PREFIX.length) {
                return cls.slice(LANG_CLASS_PREFIX.length);
            }
        }
        return '';
    }

    /**
     * Idempotently enhances a single .forge-markdown <pre> block without reparenting it
     * or altering its <code> node so live-streaming MarkupString updates never fight Blazor diffing.
     * @param {Element} preEl
     */
    function enhanceMarkdownCodeBlock(preEl) {
        if (!preEl || preEl.getAttribute(CODE_ENHANCED_ATTR) === 'true') return;
        const codeEl = preEl.querySelector('code');
        if (!codeEl) return;

        preEl.setAttribute(CODE_ENHANCED_ATTR, 'true');

        if (preEl.querySelector(':scope > .forge-code-toolbar')) return;

        const toolbar = document.createElement('div');
        toolbar.className = 'forge-code-toolbar';
        toolbar.setAttribute('contenteditable', 'false');

        const langSpan = document.createElement('span');
        langSpan.className = 'forge-code-lang font-mono';
        langSpan.textContent = extractCodeLanguageLabel(codeEl);
        toolbar.appendChild(langSpan);

        const copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.className = 'forge-code-copy-btn';
        copyBtn.setAttribute('data-ncf-copy-code', 'true');
        copyBtn.setAttribute('aria-label', 'Copy code block to clipboard');
        copyBtn.textContent = CODE_COPY_LABEL;
        toolbar.appendChild(copyBtn);

        preEl.insertBefore(toolbar, preEl.firstChild);
    }

    /**
     * Enhances all unenhanced .forge-markdown <pre> blocks within the given root node.
     * @param {ParentNode} [root=document]
     */
    window.NightCodeForge.enhanceMarkdownCodeBlocks = function (root) {
        const scope = root && typeof root.querySelectorAll === 'function' ? root : document;
        if (!scope || typeof scope.querySelectorAll !== 'function') return;

        if (scope.matches && scope.matches('.forge-markdown pre')) {
            enhanceMarkdownCodeBlock(scope);
        }

        const blocks = scope.querySelectorAll('.forge-markdown pre');
        for (let i = 0; i < blocks.length; i++) {
            enhanceMarkdownCodeBlock(blocks[i]);
        }
    };

    let codeCopyEnhancerInitialized = false;
    let codeEnhanceRafPending = false;

    function scheduleCodeBlockEnhancement() {
        if (codeEnhanceRafPending) return;
        codeEnhanceRafPending = true;
        const run = function () {
            codeEnhanceRafPending = false;
            window.NightCodeForge.enhanceMarkdownCodeBlocks(document);
        };
        if (typeof requestAnimationFrame === 'function') {
            requestAnimationFrame(run);
        } else {
            run();
        }
    }

    function initMarkdownCodeCopyEnhancer() {
        if (codeCopyEnhancerInitialized || typeof document === 'undefined') return;
        codeCopyEnhancerInitialized = true;

        document.addEventListener('click', function (e) {
            const target = e.target;
            if (!target || typeof target.closest !== 'function') return;
            const btn = target.closest('.forge-code-copy-btn[data-ncf-copy-code="true"]');
            if (!btn) return;

            const preEl = btn.closest('pre');
            const codeEl = preEl ? preEl.querySelector('code') : null;
            if (!codeEl) return;

            const text = codeEl.textContent || '';
            window.NightCodeForge.copyTextToClipboard(text).then(function (ok) {
                btn.textContent = ok ? CODE_COPIED_LABEL : CODE_COPY_FAILED_LABEL;
                btn.classList.toggle('copied', ok);
                if (btn._ncfCopyTimer) {
                    clearTimeout(btn._ncfCopyTimer);
                }
                btn._ncfCopyTimer = setTimeout(function () {
                    btn.textContent = CODE_COPY_LABEL;
                    btn.classList.remove('copied');
                    btn._ncfCopyTimer = null;
                }, CODE_COPY_RESET_MS);
            });
        });

        window.NightCodeForge.enhanceMarkdownCodeBlocks(document);

        if (typeof MutationObserver !== 'undefined' && document.body) {
            const observer = new MutationObserver(function (mutations) {
                for (let i = 0; i < mutations.length; i++) {
                    const added = mutations[i].addedNodes;
                    if (!added || added.length === 0) continue;
                    for (let j = 0; j < added.length; j++) {
                        const node = added[j];
                        if (!node || node.nodeType !== 1) continue;
                        if (node.classList && node.classList.contains('forge-code-toolbar')) continue;
                        if (node.tagName === 'PRE' ||
                            node.tagName === 'CODE' ||
                            (typeof node.querySelector === 'function' && node.querySelector('pre'))) {
                            scheduleCodeBlockEnhancement();
                            return;
                        }
                    }
                }
            });
            observer.observe(document.body, { childList: true, subtree: true });
        }
    }

    if (typeof document !== 'undefined') {
        if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', initMarkdownCodeCopyEnhancer);
        } else {
            initMarkdownCodeCopyEnhancer();
        }
    }

    /**
     * Registers the PWA service worker when supported and running in a secure context or loopback.
     */
    window.NightCodeForge.registerServiceWorker = function () {
        if ('serviceWorker' in navigator && (window.isSecureContext || location.hostname === 'localhost' || location.hostname === '127.0.0.1' || location.hostname === '[::1]')) {
            navigator.serviceWorker.register('/service-worker.js').catch(function (err) {
                console.warn('Service worker registration failed:', err);
            });
        }
    };

    window.NightCodeForge.registerServiceWorker();

    /**
     * Polls the host health endpoint after a supervised restart-swap and navigates once back online in Active mode.
     * Returns immediately so Blazor does not await across SignalR circuit shutdown.
     * @param {string} healthUrl
     * @param {string} targetUrl
     * @param {string=} previousBootId
     */
    window.NightCodeForge.waitForRestartAndReload = function (healthUrl, targetUrl, previousBootId) {
        (async function () {
            const deadline = Date.now() + 90000;
            let effectiveBootId = previousBootId || null;
            let sawDowntime = false;

            if (!effectiveBootId) {
                try {
                    const initialResp = await fetch(healthUrl, { cache: 'no-store' });
                    if (initialResp.ok) {
                        const initialPayload = await initialResp.json().catch(() => null);
                        effectiveBootId = initialPayload && initialPayload.bootId ? initialPayload.bootId : null;
                    } else {
                        sawDowntime = true;
                    }
                } catch (_) {
                    sawDowntime = true;
                }
            }

            await new Promise(resolve => setTimeout(resolve, 400));

            while (Date.now() < deadline) {
                try {
                    const response = await fetch(healthUrl, { cache: 'no-store' });
                    if (response.ok) {
                        const payload = await response.json().catch(() => null);
                        const newBootId = payload && payload.bootId ? payload.bootId : null;
                        const isReadyActive = payload && payload.ready === true && payload.ownershipState === 'Active';
                        if (isReadyActive && (sawDowntime || (effectiveBootId && newBootId && newBootId !== effectiveBootId))) {
                            window.location.assign(targetUrl || '/');
                            return;
                        }
                    } else {
                        sawDowntime = true;
                    }
                } catch (_) {
                    sawDowntime = true;
                }
                await new Promise(resolve => setTimeout(resolve, 400));
            }

            window.location.assign(targetUrl || '/');
        })();
    };

    const activeDiffShortcutHandlers = new Map();

    /**
     * Checks whether an event target or active element is an editable form control
     * where keyboard navigation shortcuts must be suppressed.
     * @param {EventTarget|null|undefined} target
     * @returns {boolean}
     */
    function isEditableElement(target) {
        const candidates = [target, document.activeElement];
        for (let i = 0; i < candidates.length; i++) {
            let el = candidates[i];
            if (!el) continue;
            if (el.nodeType === 3) {
                el = el.parentElement;
            }
            if (!el || el.nodeType !== 1) continue;
            const tag = el.tagName ? el.tagName.toUpperCase() : '';
            if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
                return true;
            }
            if (typeof el.isContentEditable === 'boolean') {
                if (el.isContentEditable) {
                    return true;
                }
            } else if (typeof el.closest === 'function' &&
                el.closest('[contenteditable]:not([contenteditable="false"])')) {
                return true;
            }
            if (typeof el.closest === 'function' && el.closest('input, textarea, select')) {
                return true;
            }
        }
        return false;
    }

    /**
     * Registers guarded Alt+ArrowUp / Alt+ArrowDown shortcuts for stepping between diff files.
     * Strictly ignores keystrokes whenever focus is inside input, textarea, select, or [contenteditable].
     * @param {string} instanceId - Unique component instance key for clean disposal.
     * @param {object} dotNetRef - DotNetObjectReference exposing OnDiffFileShortcutAsync(direction).
     */
    window.NightCodeForge.registerDiffFileShortcuts = function (instanceId, dotNetRef) {
        if (!instanceId || !dotNetRef || typeof document === 'undefined') return;
        window.NightCodeForge.disposeDiffFileShortcuts(instanceId);

        const handler = function (e) {
            if (!e || !e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
            if (commandPaletteModalEl) return;
            if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
            if (isEditableElement(e.target)) return;

            e.preventDefault();
            const direction = e.key === 'ArrowUp' ? 'prev' : 'next';
            dotNetRef.invokeMethodAsync('OnDiffFileShortcutAsync', direction).catch(function (err) {
                console.warn('NightCodeForge: diff file shortcut dispatch failed', err);
            });
        };

        document.addEventListener('keydown', handler);
        activeDiffShortcutHandlers.set(instanceId, handler);
    };

    /**
     * Disposes the Alt+ArrowUp / Alt+ArrowDown keyboard shortcut listener for the given component instance.
     * @param {string} instanceId
     */
    window.NightCodeForge.disposeDiffFileShortcuts = function (instanceId) {
        if (!instanceId || typeof document === 'undefined') return;
        const handler = activeDiffShortcutHandlers.get(instanceId);
        if (handler) {
            document.removeEventListener('keydown', handler);
            activeDiffShortcutHandlers.delete(instanceId);
        }
    };

    /**
     * Saves a string value in localStorage with graceful fallback when storage is unavailable.
     * @param {string} key
     * @param {string|null|undefined} value
     * @returns {boolean}
     */
    window.NightCodeForge.saveLocalStorageItem = function (key, value) {
        if (!key || typeof window.localStorage === 'undefined') {
            return false;
        }
        try {
            if (value === null || value === undefined) {
                window.localStorage.removeItem(key);
            } else {
                window.localStorage.setItem(key, String(value));
            }
            return true;
        } catch (err) {
            console.warn('NightCodeForge: unable to save localStorage item', err);
            return false;
        }
    };

    /**
     * Loads a string value from localStorage, returning null when absent or unavailable.
     * @param {string} key
     * @returns {string|null}
     */
    window.NightCodeForge.loadLocalStorageItem = function (key) {
        if (!key || typeof window.localStorage === 'undefined') {
            return null;
        }
        try {
            return window.localStorage.getItem(key);
        } catch (err) {
            console.warn('NightCodeForge: unable to load localStorage item', err);
            return null;
        }
    };

    /**
     * Returns the visible content-box width and height (clientWidth/clientHeight minus computed padding)
     * of an element, or null if missing.
     * @param {string} elementId
     * @returns {{ width: number, height: number } | null}
     */
    window.NightCodeForge.getElementClientSize = function (elementId) {
        if (!elementId || typeof document === 'undefined') {
            return null;
        }
        const el = document.getElementById(elementId);
        if (!el) {
            return null;
        }
        let width = el.clientWidth || 0;
        let height = el.clientHeight || 0;
        if (window.getComputedStyle) {
            const style = window.getComputedStyle(el);
            const padX = (parseFloat(style.paddingLeft) || 0) + (parseFloat(style.paddingRight) || 0);
            const padY = (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0);
            width = Math.max(0, width - padX);
            height = Math.max(0, height - padY);
        }
        return {
            width: width,
            height: height
        };
    };

    let commandPaletteKeyHandler = null;
    let commandPaletteFocusTrapHandler = null;
    let commandPaletteLastFocused = null;
    let commandPaletteModalEl = null;

    function getFocusableElements(container) {
        if (!container || typeof container.querySelectorAll !== 'function') {
            return [];
        }
        const nodes = container.querySelectorAll(
            'input:not([disabled]), button:not([disabled]), select:not([disabled]), textarea:not([disabled]), a[href], [tabindex]:not([tabindex="-1"])'
        );
        const focusable = [];
        for (let i = 0; i < nodes.length; i++) {
            const el = nodes[i];
            if (el && el.offsetParent !== null) {
                focusable.push(el);
            }
        }
        return focusable;
    }

    /**
     * Registers the global Ctrl+K / Cmd+K shortcut to toggle the Command Palette.
     * @param {object} dotNetRef - DotNetObjectReference exposing ToggleCommandPaletteFromJs().
     */
    window.NightCodeForge.registerCommandPalette = function (dotNetRef) {
        window.NightCodeForge.unregisterCommandPalette();
        if (!dotNetRef || typeof document === 'undefined') {
            return;
        }

        commandPaletteKeyHandler = function (e) {
            if (!e || e.repeat || !(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) {
                return;
            }
            if (!e.key || e.key.toLowerCase() !== 'k') {
                return;
            }

            e.preventDefault();
            dotNetRef.invokeMethodAsync('ToggleCommandPaletteFromJs').catch(function (err) {
                console.warn('NightCodeForge: command palette toggle failed', err);
            });
        };

        document.addEventListener('keydown', commandPaletteKeyHandler);
    };

    /**
     * Unregisters the global Ctrl+K / Cmd+K shortcut and tears down any active focus trap.
     */
    window.NightCodeForge.unregisterCommandPalette = function () {
        if (commandPaletteKeyHandler && typeof document !== 'undefined') {
            document.removeEventListener('keydown', commandPaletteKeyHandler);
        }
        commandPaletteKeyHandler = null;
        window.NightCodeForge.closeCommandPaletteFocus();
    };

    /**
     * Captures the previously focused element, focuses the palette search input,
     * and traps Tab navigation inside the dialog while it remains open.
     * @param {string} modalId
     * @param {string} inputId
     */
    window.NightCodeForge.openCommandPaletteFocus = function (modalId, inputId) {
        if (typeof document === 'undefined') {
            return;
        }

        if (!commandPaletteLastFocused && document.activeElement && document.activeElement !== document.body) {
            commandPaletteLastFocused = document.activeElement;
        }

        if (commandPaletteFocusTrapHandler && commandPaletteModalEl) {
            commandPaletteModalEl.removeEventListener('keydown', commandPaletteFocusTrapHandler);
        }

        commandPaletteModalEl = modalId ? document.getElementById(modalId) : null;

        if (commandPaletteModalEl) {
            commandPaletteFocusTrapHandler = function (e) {
                if (!e) {
                    return;
                }
                if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
                    e.preventDefault();
                    return;
                }
                if (e.key !== 'Tab') {
                    return;
                }

                const focusable = getFocusableElements(commandPaletteModalEl);
                if (focusable.length === 0) {
                    e.preventDefault();
                    return;
                }

                const first = focusable[0];
                const last = focusable[focusable.length - 1];
                const active = document.activeElement;

                if (e.shiftKey) {
                    if (active === first || !commandPaletteModalEl.contains(active)) {
                        e.preventDefault();
                        last.focus();
                    }
                } else {
                    if (active === last || !commandPaletteModalEl.contains(active)) {
                        e.preventDefault();
                        first.focus();
                    }
                }
            };
            commandPaletteModalEl.addEventListener('keydown', commandPaletteFocusTrapHandler);
        }

        const input = inputId ? document.getElementById(inputId) : null;
        if (input && typeof input.focus === 'function') {
            input.focus();
        } else if (typeof requestAnimationFrame === 'function') {
            requestAnimationFrame(function () {
                const deferredInput = inputId ? document.getElementById(inputId) : null;
                if (deferredInput && typeof deferredInput.focus === 'function') {
                    deferredInput.focus();
                }
            });
        }
    };

    /**
     * Releases the Command Palette focus trap and restores focus to the element active before opening.
     */
    window.NightCodeForge.closeCommandPaletteFocus = function () {
        if (commandPaletteFocusTrapHandler && commandPaletteModalEl) {
            commandPaletteModalEl.removeEventListener('keydown', commandPaletteFocusTrapHandler);
        }
        commandPaletteFocusTrapHandler = null;
        commandPaletteModalEl = null;

        const target = commandPaletteLastFocused;
        commandPaletteLastFocused = null;
        if (target && target.isConnected && typeof target.focus === 'function') {
            target.focus();
        }
    };

    /**
     * Scrolls the highlighted Command Palette option into view without shifting the outer page.
     * @param {string} itemId
     */
    window.NightCodeForge.scrollActiveCommandItemIntoView = function (itemId) {
        if (!itemId || typeof document === 'undefined') {
            return;
        }
        const el = document.getElementById(itemId);
        if (el && typeof el.scrollIntoView === 'function') {
            el.scrollIntoView({ block: 'nearest' });
        }
    };

    const activeAutoGrowHandlers = new Map();
    const COMPOSER_MAX_HEIGHT_PX = 180;

    function resizeAutoGrowTextarea(el) {
        if (!el) return;
        el.style.height = 'auto';
        const nextHeight = Math.min(el.scrollHeight || 0, COMPOSER_MAX_HEIGHT_PX);
        if (nextHeight > 0) {
            el.style.height = nextHeight + 'px';
        }
        el.style.overflowY = (el.scrollHeight || 0) > COMPOSER_MAX_HEIGHT_PX ? 'auto' : 'hidden';
    }

    /**
     * Enables smooth auto-growing height up to a capped max height on a composer textarea.
     * @param {string} elementId
     */
    window.NightCodeForge.initComposerAutoGrow = function (elementId) {
        if (!elementId || typeof document === 'undefined') return;
        window.NightCodeForge.disposeComposerAutoGrow(elementId);
        const el = document.getElementById(elementId);
        if (!el) return;

        const handler = function () {
            resizeAutoGrowTextarea(el);
        };
        el.addEventListener('input', handler);
        activeAutoGrowHandlers.set(elementId, { el: el, handler: handler });
        resizeAutoGrowTextarea(el);
    };

    /**
     * Re-computes textarea height after programmatic value changes (Quick Prompt, draft load, clear).
     * @param {string} elementId
     */
    window.NightCodeForge.syncComposerAutoGrow = function (elementId) {
        if (!elementId || typeof document === 'undefined') return;
        const el = document.getElementById(elementId);
        if (!el) return;
        requestAnimationFrame(function () {
            resizeAutoGrowTextarea(el);
        });
    };

    /**
     * Disposes the auto-grow listener for a composer textarea.
     * @param {string} elementId
     */
    window.NightCodeForge.disposeComposerAutoGrow = function (elementId) {
        const entry = activeAutoGrowHandlers.get(elementId);
        if (entry && entry.el && entry.handler) {
            entry.el.removeEventListener('input', entry.handler);
        }
        activeAutoGrowHandlers.delete(elementId);
    };

    const activeSplitterHandlers = new Map();

    /**
     * Enables pointer-drag resizing of the Ideation split pane by updating --ideation-split live
     * and notifying Blazor with the clamped chat width percentage when dragging completes.
     * @param {string} splitterId
     * @param {string} gridId
     * @param {object} dotNetRef
     * @param {number} minPercent
     * @param {number} maxPercent
     */
    window.NightCodeForge.initIdeationSplitter = function (splitterId, gridId, dotNetRef, minPercent, maxPercent) {
        if (!splitterId || !gridId || typeof document === 'undefined') return;
        window.NightCodeForge.disposeIdeationSplitter(splitterId);

        const splitter = document.getElementById(splitterId);
        const grid = document.getElementById(gridId);
        if (!splitter || !grid) return;

        const minPct = (typeof minPercent === 'number' && Number.isFinite(minPercent)) ? minPercent : 40;
        const maxPct = (typeof maxPercent === 'number' && Number.isFinite(maxPercent)) ? maxPercent : 80;

        let isDragging = false;
        let lastPercent = null;

        const computePercent = function (clientX) {
            const rect = grid.getBoundingClientRect();
            if (!rect || rect.width <= 0) return null;
            const raw = ((clientX - rect.left) / rect.width) * 100;
            return Math.round(Math.min(maxPct, Math.max(minPct, raw)) * 10) / 10;
        };

        const onPointerDown = function (e) {
            if (e.button !== undefined && e.button !== 0) return;
            isDragging = true;
            lastPercent = null;
            splitter.classList.add('dragging');
            grid.classList.add('resizing');
            if (typeof splitter.setPointerCapture === 'function' && e.pointerId !== undefined) {
                try {
                    splitter.setPointerCapture(e.pointerId);
                } catch (_) {
                    // Benign when synthetic or already-released pointer IDs do not support capture.
                }
            }
            e.preventDefault();
        };

        const onPointerMove = function (e) {
            if (!isDragging) return;
            const pct = computePercent(e.clientX);
            if (pct === null) return;
            lastPercent = pct;
            grid.style.setProperty('--ideation-split', pct + '%');
        };

        const onPointerEnd = function (e) {
            if (!isDragging) return;
            isDragging = false;
            splitter.classList.remove('dragging');
            grid.classList.remove('resizing');
            if (typeof splitter.releasePointerCapture === 'function' && e.pointerId !== undefined) {
                try {
                    splitter.releasePointerCapture(e.pointerId);
                } catch (_) {
                    // Benign when pointer capture was not active or already released.
                }
            }
            if (lastPercent !== null && dotNetRef && typeof dotNetRef.invokeMethodAsync === 'function') {
                dotNetRef.invokeMethodAsync('OnSplitterResizedAsync', lastPercent).catch(function (err) {
                    console.warn('NightCodeForge: splitter resize callback failed', err);
                });
            }
        };

        splitter.addEventListener('pointerdown', onPointerDown);
        window.addEventListener('pointermove', onPointerMove);
        window.addEventListener('pointerup', onPointerEnd);
        window.addEventListener('pointercancel', onPointerEnd);

        activeSplitterHandlers.set(splitterId, {
            splitter: splitter,
            grid: grid,
            onPointerDown: onPointerDown,
            onPointerMove: onPointerMove,
            onPointerEnd: onPointerEnd
        });
    };

    /**
     * Disposes pointer-drag resize listeners for the Ideation splitter.
     * @param {string} splitterId
     */
    window.NightCodeForge.disposeIdeationSplitter = function (splitterId) {
        const entry = activeSplitterHandlers.get(splitterId);
        if (!entry) return;
        entry.splitter.classList.remove('dragging');
        entry.grid.classList.remove('resizing');
        entry.splitter.removeEventListener('pointerdown', entry.onPointerDown);
        window.removeEventListener('pointermove', entry.onPointerMove);
        window.removeEventListener('pointerup', entry.onPointerEnd);
        window.removeEventListener('pointercancel', entry.onPointerEnd);
        activeSplitterHandlers.delete(splitterId);
    };

    const activeDropZoneHandlers = new Map();

    /**
     * Enables flicker-free drag-and-drop file attachment across the entire composer container
     * by forwarding dropped files into the target Blazor <InputFile> element and firing change.
     * @param {string} zoneId - The DOM id of the drop zone container element.
     * @param {string} fileInputId - The DOM id of the hidden <InputFile> element.
     */
    window.NightCodeForge.initComposerDropZone = function (zoneId, fileInputId) {
        if (!zoneId || !fileInputId || typeof document === 'undefined') return;
        window.NightCodeForge.disposeComposerDropZone(zoneId);

        const zone = document.getElementById(zoneId);
        if (!zone) return;

        let dragDepth = 0;

        const hasFiles = function (e) {
            const types = e && e.dataTransfer && e.dataTransfer.types;
            if (!types) return false;
            for (let i = 0; i < types.length; i++) {
                if (types[i] === 'Files') return true;
            }
            return false;
        };

        const clearDragState = function () {
            dragDepth = 0;
            zone.classList.remove('drag-over');
        };

        const onDragEnter = function (e) {
            if (!hasFiles(e)) return;
            e.preventDefault();
            dragDepth++;
            zone.classList.add('drag-over');
        };

        const onDragOver = function (e) {
            if (!hasFiles(e)) return;
            e.preventDefault();
            if (e.dataTransfer) {
                e.dataTransfer.dropEffect = 'copy';
            }
            zone.classList.add('drag-over');
        };

        const onDragLeave = function (e) {
            if (!hasFiles(e) && dragDepth === 0) return;
            e.preventDefault();
            dragDepth = Math.max(0, dragDepth - 1);
            if (dragDepth === 0) {
                zone.classList.remove('drag-over');
            }
        };

        const onDrop = function (e) {
            if (!hasFiles(e)) {
                clearDragState();
                return;
            }
            e.preventDefault();
            clearDragState();

            const fileInput = document.getElementById(fileInputId);
            if (!fileInput || fileInput.disabled || !e.dataTransfer || !e.dataTransfer.files || e.dataTransfer.files.length === 0) {
                return;
            }

            if (typeof DataTransfer === 'function') {
                const dt = new DataTransfer();
                for (let i = 0; i < e.dataTransfer.files.length; i++) {
                    dt.items.add(e.dataTransfer.files[i]);
                }
                fileInput.files = dt.files;
            } else {
                fileInput.files = e.dataTransfer.files;
            }

            fileInput.dispatchEvent(new Event('change', { bubbles: true }));
        };

        zone.addEventListener('dragenter', onDragEnter);
        zone.addEventListener('dragover', onDragOver);
        zone.addEventListener('dragleave', onDragLeave);
        zone.addEventListener('drop', onDrop);

        activeDropZoneHandlers.set(zoneId, {
            zone: zone,
            onDragEnter: onDragEnter,
            onDragOver: onDragOver,
            onDragLeave: onDragLeave,
            onDrop: onDrop
        });
    };

    /**
     * Disposes drag-and-drop listeners registered for a composer drop zone.
     * @param {string} zoneId
     */
    window.NightCodeForge.disposeComposerDropZone = function (zoneId) {
        const entry = activeDropZoneHandlers.get(zoneId);
        if (!entry) return;
        entry.zone.classList.remove('drag-over');
        entry.zone.removeEventListener('dragenter', entry.onDragEnter);
        entry.zone.removeEventListener('dragover', entry.onDragOver);
        entry.zone.removeEventListener('dragleave', entry.onDragLeave);
        entry.zone.removeEventListener('drop', entry.onDrop);
        activeDropZoneHandlers.delete(zoneId);
    };
})();

