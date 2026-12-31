// 工作台轻量交互脚本：智能自动滚屏、接收区局部 Ctrl+A、剪贴板复制、多行发送快捷键与设置页滚动联动。

export function scrollToBottom(element, force = false) {
    if (!element) {
        return;
    }

    // 用户已经主动往上翻阅时，除非明确点击“回到底部”(force=true)，否则绝不抢拉滚动条。
    if (!force && element.dataset.userScrolledUp === "true") {
        return;
    }

    if (force) {
        // 给予 250ms 保护窗口，避免高速数据在点击“回到底部”的瞬间撑高内容导致误判为上翻。
        element.dataset.forceBottomUntil = String(Date.now() + 250);
    }

    element.dataset.userScrolledUp = "false";
    element.scrollTop = element.scrollHeight;
    element.dataset.lastScrollTop = String(element.scrollTop);
}

export function scrollToEntry(container, entryId) {
    if (!container || !entryId) {
        return;
    }

    const target = container.querySelector(`[data-entry-id="${entryId}"]`);
    if (target) {
        target.scrollIntoView({ behavior: "smooth", block: "center" });
    }
}

export function attachAutoScrollWatcher(element, dotNetRef) {
    if (!element || !dotNetRef) {
        return null;
    }

    let lastNearBottom = true;
    let userScrollUpIntentUntil = 0;
    let lastWheelResumeAt = 0;
    let isDraggingSelection = false;

    // 只有真实的用户向上交互（滚轮上滑、按住滚动条、方向/翻页键）才允许锁定停止自动滚底，
    // 彻底杜绝高速日志达到行数上限从顶部裁剪 DOM 时，浏览器自动钳位 scrollTop 造成的误停。
    const markUserScrollUpIntent = () => {
        userScrollUpIntentUntil = Date.now() + 400;
    };

    const onWheel = (e) => {
        if (e.deltaY < 0) {
            markUserScrollUpIntent();
        } else if (e.deltaY > 0) {
            // 用户在已经贴底的情况下继续向下滚动滚轮（如从搜索跳转停在最后一条后想恢复滚屏）：
            // 此时 scrollTop 已到底不会再触发 scroll 事件，主动通知 Blazor 解除暂停并贴底跟随。
            const distanceToBottom = element.scrollHeight - element.scrollTop - element.clientHeight;
            const now = Date.now();
            if (distanceToBottom <= 28 && now - lastWheelResumeAt >= 150) {
                lastWheelResumeAt = now;
                lastNearBottom = true;
                element.dataset.userScrolledUp = "false";
                dotNetRef.invokeMethodAsync("OnTerminalScrollPositionChanged", true);
            }
        }
    };

    const onPointerDown = () => {
        markUserScrollUpIntent();
    };

    const onScroll = () => {
        const forceUntil = Number(element.dataset.forceBottomUntil || "0");
        if (Date.now() < forceUntil) {
            element.scrollTop = element.scrollHeight;
            element.dataset.userScrolledUp = "false";
            if (!lastNearBottom) {
                lastNearBottom = true;
                dotNetRef.invokeMethodAsync("OnTerminalScrollPositionChanged", true);
            }
            return;
        }

        // 距离底部 28px 以内视为贴底。
        const distanceToBottom = element.scrollHeight - element.scrollTop - element.clientHeight;
        let isNearBottom = distanceToBottom <= 28;

        // 如果当前原本在贴底跟随状态，且没有真实的用户上滚意图，则维持贴底，绝不因 DOM 裁剪自动停住。
        if (!isNearBottom && lastNearBottom && Date.now() > userScrollUpIntentUntil) {
            isNearBottom = true;
        }

        element.dataset.userScrolledUp = isNearBottom ? "false" : "true";
        if (isNearBottom !== lastNearBottom) {
            lastNearBottom = isNearBottom;
            dotNetRef.invokeMethodAsync("OnTerminalScrollPositionChanged", isNearBottom);
        }
    };

    const onKeyDown = (e) => {
        if (e.key === "PageUp" || e.key === "ArrowUp" || e.key === "Home") {
            markUserScrollUpIntent();
        }

        // 在接收区按 Ctrl+A / Cmd+A 时，仅全选接收区内部的日志文本，避免选中整个页面按钮。
        if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === "a") {
            e.preventDefault();
            const selection = window.getSelection();
            if (!selection) {
                return;
            }
            const range = document.createRange();
            range.selectNodeContents(element);
            selection.removeAllRanges();
            selection.addRange(range);
        }
    };

    const resolveRowAtY = (rect, contentRight, clampedY) => {
        const probeX = Math.min(contentRight - 8, rect.left + 24);
        const hit = document.elementFromPoint(probeX, clampedY);
        const row = hit?.closest?.(".ls-log-row");
        if (row && element.contains(row)) {
            return row;
        }

        // 若落在空白区（如日志不足一屏时的下方空白），回退到首行或末行。
        const rows = element.querySelectorAll(".ls-log-row");
        if (rows.length === 0) {
            return null;
        }

        const firstRect = rows[0].getBoundingClientRect();
        if (clampedY <= firstRect.top) {
            return rows[0];
        }

        return rows[rows.length - 1];
    };

    const resolveSelectionPoint = (clientX, clientY) => {
        const rect = element.getBoundingClientRect();
        const contentRight = rect.left + element.clientWidth;
        const clampedY = Math.max(rect.top + 6, Math.min(rect.bottom - 6, clientY));

        if (clientX < rect.left + 18) {
            // 光标在左侧栏或左内边距外：钉在当前垂直行高的行首。
            const row = resolveRowAtY(rect, contentRight, clampedY);
            return row ? { node: row, offset: 0 } : null;
        }

        if (clientX > contentRight - 4) {
            // 光标在右侧滚动条或窗口右外：钉在当前垂直行高的行尾。
            const row = resolveRowAtY(rect, contentRight, clampedY);
            return row ? { node: row, offset: row.childNodes.length } : null;
        }

        if (document.caretRangeFromPoint) {
            const clampedX = Math.max(rect.left + 18, Math.min(contentRight - 4, clientX));
            const range = document.caretRangeFromPoint(clampedX, clampedY);
            if (range && element.contains(range.startContainer) && range.startContainer !== element) {
                return { node: range.startContainer, offset: range.startOffset };
            }
        }

        const fallbackRow = resolveRowAtY(rect, contentRight, clampedY);
        return fallbackRow ? { node: fallbackRow, offset: fallbackRow.childNodes.length } : null;
    };

    const onMouseDown = (e) => {
        if (e.button !== 0) {
            return;
        }

        const rect = element.getBoundingClientRect();
        const contentRight = rect.left + element.clientWidth;
        // 点击在右侧原生滚动条上时完全交由浏览器处理。
        if (e.clientX > contentRight) {
            return;
        }

        // 在 mousedown 阶段接管文本拖选，彻底禁用 Chromium 原生 SelectionController：
        // 避免拖入 DOM 顺序靠前的左侧栏时被浏览器原生跳选到第 1 行（彻底根除闪烁与松手回跳）。
        e.preventDefault();
        element.focus({ preventScroll: true });

        // 双击由 Blazor @ondblclick 复制整行，不产生蓝色选区闪烁。
        if (e.detail >= 2) {
            isDraggingSelection = false;
            return;
        }

        const selection = window.getSelection();
        if (!selection) {
            return;
        }

        const point = resolveSelectionPoint(e.clientX, e.clientY);
        if (!point) {
            selection.removeAllRanges();
            return;
        }

        try {
            if (e.shiftKey && selection.anchorNode && element.contains(selection.anchorNode)) {
                selection.extend(point.node, point.offset);
            } else {
                selection.collapse(point.node, point.offset);
            }
            isDraggingSelection = true;
        } catch {
            isDraggingSelection = false;
        }
    };

    const onWindowMouseMove = (e) => {
        if (!isDraggingSelection) {
            return;
        }

        if ((e.buttons & 1) === 0) {
            isDraggingSelection = false;
            return;
        }

        const selection = window.getSelection();
        if (!selection || !selection.anchorNode || !element.contains(selection.anchorNode)) {
            isDraggingSelection = false;
            return;
        }

        const rect = element.getBoundingClientRect();
        if (e.clientY < rect.top) {
            markUserScrollUpIntent();
            element.scrollTop = Math.max(0, element.scrollTop - 18);
        } else if (e.clientY > rect.bottom) {
            element.scrollTop = Math.min(element.scrollHeight, element.scrollTop + 18);
        }

        const point = resolveSelectionPoint(e.clientX, e.clientY);
        if (!point) {
            return;
        }

        try {
            selection.extend(point.node, point.offset);
        } catch {
            // 忽略极端 DOM 刷新瞬间导致的选区扩展异常。
        }
    };

    const onWindowMouseUp = () => {
        isDraggingSelection = false;
    };

    const formatRowFragmentLine = (container) => {
        const parts = [];
        for (const child of container.children) {
            const text = (child.textContent ?? "").replace(/\r?\n/g, "");
            if (text.length > 0) {
                parts.push(text);
            }
        }
        return parts.join(" ");
    };

    const onCopy = (e) => {
        const selection = window.getSelection();
        if (!selection || selection.isCollapsed || selection.rangeCount === 0 || !e.clipboardData) {
            return;
        }

        const range = selection.getRangeAt(0);
        if (!element.contains(range.commonAncestorContainer)) {
            return;
        }

        const fragment = range.cloneContents();
        const rows = fragment.querySelectorAll(".ls-log-row");
        let normalized = null;

        if (rows.length > 0) {
            const lines = [];
            for (const row of rows) {
                const line = formatRowFragmentLine(row);
                if (line.length > 0) {
                    lines.push(line);
                }
            }
            normalized = lines.join("\r\n");
        } else if (fragment.querySelector(".ls-log-time, .ls-log-dir, .ls-log-body")) {
            // 单行内跨时间/方向/正文选区时合并为单行；仅在正文中局部选词则保留浏览器默认复制。
            normalized = formatRowFragmentLine(fragment);
        }

        if (normalized !== null) {
            e.preventDefault();
            e.clipboardData.setData("text/plain", normalized);
        }
    };

    element.addEventListener("scroll", onScroll, { passive: true });
    element.addEventListener("wheel", onWheel, { passive: true });
    element.addEventListener("pointerdown", onPointerDown, { passive: true });
    element.addEventListener("keydown", onKeyDown);
    element.addEventListener("mousedown", onMouseDown);
    element.addEventListener("copy", onCopy);
    window.addEventListener("mousemove", onWindowMouseMove, true);
    window.addEventListener("mouseup", onWindowMouseUp, true);

    return {
        dispose() {
            element.removeEventListener("scroll", onScroll);
            element.removeEventListener("wheel", onWheel);
            element.removeEventListener("pointerdown", onPointerDown);
            element.removeEventListener("keydown", onKeyDown);
            element.removeEventListener("mousedown", onMouseDown);
            element.removeEventListener("copy", onCopy);
            window.removeEventListener("mousemove", onWindowMouseMove, true);
            window.removeEventListener("mouseup", onWindowMouseUp, true);
        }
    };
}

export async function copyTextToClipboard(text, clearSelection = false) {
    if (!text) {
        return false;
    }

    if (clearSelection) {
        // 清除浏览器双击文本时默认产生的单词/空白蓝色选区。
        window.getSelection()?.removeAllRanges();
    }

    try {
        if (navigator.clipboard && navigator.clipboard.writeText) {
            await navigator.clipboard.writeText(text);
            return true;
        }
    } catch {
        // 部分 WebView 场景下回退到 execCommand 复制。
    }

    const helper = document.createElement("textarea");
    helper.value = text;
    helper.style.position = "fixed";
    helper.style.opacity = "0";
    document.body.appendChild(helper);
    helper.select();
    const ok = document.execCommand("copy");
    document.body.removeChild(helper);
    if (clearSelection) {
        window.getSelection()?.removeAllRanges();
    }
    return ok;
}

export function attachSendTextareaKeyHandler(textarea, dotNetRef) {
    if (!textarea || !dotNetRef) {
        return null;
    }

    const onKeyDown = (e) => {
        if (e.isComposing) {
            return;
        }

        const presetPopupOpen = textarea.dataset.presetPickerOpen === "true";

        // Tab 唤出或切换预设指令快捷列表（拦截默认焦点跳转）。
        if (e.key === "Tab" && !e.ctrlKey && !e.altKey && !e.metaKey) {
            e.preventDefault();
            dotNetRef.invokeMethodAsync("OnSendPresetTabKey", e.shiftKey ? -1 : 1);
            return;
        }

        if (presetPopupOpen) {
            if (e.key === "Escape") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnSendPresetDismiss");
                return;
            }

            if ((e.key === "ArrowUp" || e.key === "ArrowDown") && !e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnSendPresetNavigate", e.key === "ArrowUp" ? -1 : 1);
                return;
            }

            if (e.key === "Enter" && !e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnSendPresetAcceptAsync");
                return;
            }
        }

        // Shell 式发送历史导航：仅在光标位于首行（↑）或末行（↓）且无选区时触发，不干扰多行编辑。
        if (!e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey
            && (e.key === "ArrowUp" || e.key === "ArrowDown")
            && textarea.selectionStart === textarea.selectionEnd) {
            const val = textarea.value ?? "";
            const pos = textarea.selectionStart ?? 0;
            const onFirstLine = val.lastIndexOf("\n", Math.max(0, pos - 1)) === -1;
            const onLastLine = val.indexOf("\n", pos) === -1;

            if (e.key === "ArrowUp" && onFirstLine) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnSendHistoryNavigate", -1);
                return;
            }

            if (e.key === "ArrowDown" && onLastLine) {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnSendHistoryNavigate", 1);
                return;
            }
        }

        if (e.key !== "Enter") {
            return;
        }

        const enterToSend = textarea.dataset.enterToSend === "true";
        const shouldSend = enterToSend
            ? (!e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey)
            : (e.ctrlKey || e.metaKey);

        if (shouldSend) {
            // 仅在真正触发发送时阻止换行，确保 Shift+Enter 或普通换行完全顺滑。
            e.preventDefault();
            dotNetRef.invokeMethodAsync("OnSendShortcutAsync");
        }
    };

    textarea.addEventListener("keydown", onKeyDown);

    return {
        dispose() {
            textarea.removeEventListener("keydown", onKeyDown);
        }
    };
}

export function moveCursorToEnd(textarea) {
    if (!textarea) {
        return;
    }

    const len = (textarea.value ?? "").length;
    textarea.focus();
    textarea.setSelectionRange(len, len);
}

export function attachSettingsScrollSpy(container, dotNetRef) {
    if (!container || !dotNetRef) {
        return null;
    }

    let currentId = null;

    const updateActiveSection = () => {
        const sections = Array.from(container.querySelectorAll("[data-settings-section]"));
        if (sections.length === 0) {
            return;
        }

        const containerRect = container.getBoundingClientRect();
        const atBottom = container.scrollHeight - container.scrollTop - container.clientHeight <= 16;

        let nextId = sections[0].getAttribute("data-settings-section");
        if (atBottom) {
            nextId = sections[sections.length - 1].getAttribute("data-settings-section");
        } else {
            const anchorY = containerRect.top + 88;
            for (const section of sections) {
                const rect = section.getBoundingClientRect();
                if (rect.top <= anchorY) {
                    nextId = section.getAttribute("data-settings-section");
                }
            }
        }

        if (nextId && nextId !== currentId) {
            currentId = nextId;
            dotNetRef.invokeMethodAsync("OnActiveSectionChanged", nextId);
        }
    };

    container.addEventListener("scroll", updateActiveSection, { passive: true });

    return {
        resetScroll() {
            container.scrollTop = 0;
            currentId = null;
        },
        dispose() {
            container.removeEventListener("scroll", updateActiveSection);
        }
    };
}

export function scrollToSection(container, sectionId) {
    if (!container || !sectionId) {
        return;
    }

    const target = container.querySelector(`[data-settings-section="${sectionId}"]`);
    if (target) {
        target.scrollIntoView({ behavior: "smooth", block: "start" });
    }
}

export function attachVerticalSplitter(handle, panel) {
    if (!handle || !panel) {
        return null;
    }

    let dragging = false;
    let startY = 0;
    let startHeight = 0;

    const onPointerDown = (e) => {
        dragging = true;
        startY = e.clientY;
        startHeight = panel.getBoundingClientRect().height;
        handle.setPointerCapture(e.pointerId);
        document.body.style.userSelect = "none";
        e.preventDefault();
    };

    const onPointerMove = (e) => {
        if (!dragging) {
            return;
        }

        // 向上拖动增加过滤面板高度，向下拖动缩小，限制在合理区间内。
        const delta = startY - e.clientY;
        const maxH = Math.max(200, Math.floor(window.innerHeight * 0.58));
        const nextHeight = Math.min(maxH, Math.max(130, Math.round(startHeight + delta)));
        panel.style.height = `${nextHeight}px`;
    };

    const stopDrag = (e) => {
        if (!dragging) {
            return;
        }

        dragging = false;
        if (handle.hasPointerCapture(e.pointerId)) {
            handle.releasePointerCapture(e.pointerId);
        }
        document.body.style.userSelect = "";
    };

    handle.addEventListener("pointerdown", onPointerDown);
    handle.addEventListener("pointermove", onPointerMove);
    handle.addEventListener("pointerup", stopDrag);
    handle.addEventListener("pointercancel", stopDrag);

    return {
        dispose() {
            handle.removeEventListener("pointerdown", onPointerDown);
            handle.removeEventListener("pointermove", onPointerMove);
            handle.removeEventListener("pointerup", stopDrag);
            handle.removeEventListener("pointercancel", stopDrag);
        }
    };
}

export function attachWaveRangeNavigator(track, dotNetRef) {
    if (!track || !dotNetRef) {
        return null;
    }

    const MIN_SPAN = 0.05;
    let mode = null;
    let originX = 0;
    let originStart = 0;
    let originEnd = 1;
    let pendingRange = null;
    let rafId = 0;

    const clamp = (v, min, max) => Math.min(max, Math.max(min, v));

    const flush = () => {
        rafId = 0;
        if (!pendingRange) {
            return;
        }
        const [s, e] = pendingRange;
        pendingRange = null;
        dotNetRef.invokeMethodAsync("OnRangeChanged", s, e);
    };

    const emit = (s, e) => {
        pendingRange = [s, e];
        if (!rafId) {
            rafId = requestAnimationFrame(flush);
        }
    };

    const onPointerDown = (e) => {
        if (e.button !== 0) {
            return;
        }

        const rect = track.getBoundingClientRect();
        if (rect.width <= 0) {
            return;
        }

        originStart = parseFloat(track.dataset.start || "0");
        originEnd = parseFloat(track.dataset.end || "1");
        originX = e.clientX;

        const targetMode = e.target?.closest?.("[data-drag-mode]")?.getAttribute("data-drag-mode");
        if (targetMode === "left" || targetMode === "right" || targetMode === "move") {
            mode = targetMode;
        } else {
            // 点击空白缩略图区域时，把当前窗口中心快速移动到点击处，并允许顺势拖动。
            const clickRatio = clamp((e.clientX - rect.left) / rect.width, 0, 1);
            const span = Math.max(MIN_SPAN, originEnd - originStart);
            const nextStart = clamp(clickRatio - span / 2, 0, 1 - span);
            originStart = nextStart;
            originEnd = nextStart + span;
            mode = "move";
            emit(originStart, originEnd);
        }

        track.setPointerCapture(e.pointerId);
        document.body.style.userSelect = "none";
        e.preventDefault();
    };

    const onPointerMove = (e) => {
        if (!mode) {
            return;
        }

        const rect = track.getBoundingClientRect();
        if (rect.width <= 0) {
            return;
        }

        const dx = (e.clientX - originX) / rect.width;
        let nextStart = originStart;
        let nextEnd = originEnd;

        if (mode === "move") {
            const span = originEnd - originStart;
            nextStart = clamp(originStart + dx, 0, 1 - span);
            nextEnd = nextStart + span;
        } else if (mode === "left") {
            nextStart = clamp(originStart + dx, 0, originEnd - MIN_SPAN);
        } else if (mode === "right") {
            nextEnd = clamp(originEnd + dx, originStart + MIN_SPAN, 1);
        }

        emit(nextStart, nextEnd);
    };

    const stopDrag = (e) => {
        if (!mode) {
            return;
        }

        mode = null;
        if (track.hasPointerCapture(e.pointerId)) {
            track.releasePointerCapture(e.pointerId);
        }
        document.body.style.userSelect = "";
    };

    track.addEventListener("pointerdown", onPointerDown);
    track.addEventListener("pointermove", onPointerMove);
    track.addEventListener("pointerup", stopDrag);
    track.addEventListener("pointercancel", stopDrag);

    return {
        dispose() {
            if (rafId) {
                cancelAnimationFrame(rafId);
                rafId = 0;
            }
            track.removeEventListener("pointerdown", onPointerDown);
            track.removeEventListener("pointermove", onPointerMove);
            track.removeEventListener("pointerup", stopDrag);
            track.removeEventListener("pointercancel", stopDrag);
        }
    };
}

export function attachWaveHoverTracker(svg, dotNetRef) {
    if (!svg || !dotNetRef) {
        return null;
    }

    const PLOT_LEFT = 58;
    const PLOT_RIGHT = 864;
    const PLOT_WIDTH = PLOT_RIGHT - PLOT_LEFT;
    const EDGE_HIT_PX = 8;

    let rafId = 0;
    let pendingPoint = null;
    let dragMode = null; // "create" | "move" | "resize-left" | "resize-right" | "pan"
    let dragStartRatio = 0;
    let dragCurrentRatio = 0;
    let activePointerId = null;

    const toSvgLocal = (clientX, clientY) => {
        const ctm = svg.getScreenCTM();
        if (!ctm) {
            return null;
        }
        const pt = svg.createSVGPoint();
        pt.x = clientX;
        pt.y = clientY;
        return pt.matrixTransform(ctm.inverse());
    };

    const clampRatio = (svgX) => Math.min(1, Math.max(0, (svgX - PLOT_LEFT) / PLOT_WIDTH));

    const getSelectionEdges = () => {
        const raw1 = svg.dataset.selX1;
        const raw2 = svg.dataset.selX2;
        if (!raw1 || !raw2) {
            return null;
        }
        const x1 = Number(raw1);
        const x2 = Number(raw2);
        if (!Number.isFinite(x1) || !Number.isFinite(x2)) {
            return null;
        }
        return { x1: Math.min(x1, x2), x2: Math.max(x1, x2) };
    };

    const hitTestSelection = (localX) => {
        const edges = getSelectionEdges();
        if (!edges) {
            return null;
        }
        const distL = Math.abs(localX - edges.x1);
        const distR = Math.abs(localX - edges.x2);
        if (distL <= EDGE_HIT_PX && distL <= distR) {
            return "resize-left";
        }
        if (distR <= EDGE_HIT_PX) {
            return "resize-right";
        }
        if (localX > edges.x1 + EDGE_HIT_PX && localX < edges.x2 - EDGE_HIT_PX) {
            return "move";
        }
        return null;
    };

    const updateHoverCursor = (local) => {
        if (dragMode) {
            svg.style.cursor = (dragMode === "move" || dragMode === "pan") ? "grabbing" : "col-resize";
            return;
        }
        if (!local || local.x < 50 || local.x > 872 || local.y < 8 || local.y > 258) {
            svg.style.cursor = "";
            return;
        }
        const hit = hitTestSelection(local.x);
        if (hit === "resize-left" || hit === "resize-right") {
            svg.style.cursor = "col-resize";
        } else if (hit === "move") {
            svg.style.cursor = "grab";
        } else if (svg.dataset.canPan === "1") {
            svg.style.cursor = "grab";
        } else {
            svg.style.cursor = "";
        }
    };

    const flush = () => {
        rafId = 0;
        if (!pendingPoint) {
            return;
        }
        const pt = pendingPoint;
        pendingPoint = null;
        if (pt.panDrag) {
            dotNetRef.invokeMethodAsync("OnSvgPanMove", pt.endRatio);
        } else if (pt.selectDrag) {
            dotNetRef.invokeMethodAsync("OnSvgSelectDrag", pt.mode, pt.startRatio, pt.endRatio, true);
        } else if (pt.leave) {
            dotNetRef.invokeMethodAsync("OnSvgHoverLeave");
        } else {
            dotNetRef.invokeMethodAsync("OnSvgHoverMove", pt.x, pt.y);
        }
    };

    const onPointerDown = (e) => {
        if (e.button !== 0) {
            return;
        }
        const local = toSvgLocal(e.clientX, e.clientY);
        if (!local || local.x < 50 || local.x > 872 || local.y < 8 || local.y > 258) {
            return;
        }

        let mode = null;
        if (e.shiftKey) {
            mode = "create";
        } else {
            mode = hitTestSelection(local.x);
            if (!mode && svg.dataset.canPan === "1") {
                mode = "pan";
            }
        }

        if (!mode) {
            return;
        }

        e.preventDefault();
        dragMode = mode;
        activePointerId = e.pointerId;
        dragStartRatio = clampRatio(local.x);
        dragCurrentRatio = dragStartRatio;
        updateHoverCursor(local);
        try {
            svg.setPointerCapture(e.pointerId);
        } catch {
            // 忽略不支持指针捕获的场景。
        }
        if (dragMode === "pan") {
            dotNetRef.invokeMethodAsync("OnSvgPanBegin", dragStartRatio);
        } else {
            dotNetRef.invokeMethodAsync("OnSvgSelectDragBegin", dragMode, dragStartRatio);
        }
    };

    const onPointerMove = (e) => {
        const local = toSvgLocal(e.clientX, e.clientY);
        if (!local) {
            return;
        }

        updateHoverCursor(local);

        if (dragMode === "pan") {
            e.preventDefault();
            dragCurrentRatio = clampRatio(local.x);
            pendingPoint = { panDrag: true, endRatio: dragCurrentRatio };
        } else if (dragMode) {
            e.preventDefault();
            dragCurrentRatio = clampRatio(local.x);
            pendingPoint = { selectDrag: true, mode: dragMode, startRatio: dragStartRatio, endRatio: dragCurrentRatio };
        } else {
            pendingPoint = { leave: false, x: local.x, y: local.y };
        }

        if (!rafId) {
            rafId = requestAnimationFrame(flush);
        }
    };

    const finishSelection = (e) => {
        if (!dragMode) {
            return;
        }
        const finishedMode = dragMode;
        dragMode = null;
        if (activePointerId !== null) {
            try {
                svg.releasePointerCapture(activePointerId);
            } catch {
                // 忽略释放捕获异常。
            }
            activePointerId = null;
        }
        if (rafId) {
            cancelAnimationFrame(rafId);
            rafId = 0;
            pendingPoint = null;
        }

        const local = toSvgLocal(e.clientX, e.clientY);
        if (local) {
            dragCurrentRatio = clampRatio(local.x);
        }
        updateHoverCursor(local);

        if (finishedMode === "pan") {
            dotNetRef.invokeMethodAsync("OnSvgPanEnd", dragCurrentRatio);
        } else if (finishedMode === "create" && Math.abs(dragCurrentRatio - dragStartRatio) < 0.004) {
            dotNetRef.invokeMethodAsync("OnSvgSelectClear");
        } else {
            dotNetRef.invokeMethodAsync("OnSvgSelectDrag", finishedMode, dragStartRatio, dragCurrentRatio, false);
        }
    };

    const onPointerLeave = () => {
        if (dragMode) {
            return;
        }
        svg.style.cursor = "";
        pendingPoint = { leave: true };
        if (!rafId) {
            rafId = requestAnimationFrame(flush);
        }
    };

    const onKeyDown = (e) => {
        if (e.key === "Escape") {
            dotNetRef.invokeMethodAsync("OnSvgSelectClear");
        }
    };

    const onWheel = (e) => {
        const local = toSvgLocal(e.clientX, e.clientY);
        if (!local) {
            return;
        }
        // 仅在绘图区范围内拦截滚轮用于波形缩放，避免影响其他区域滚动。
        if (local.x >= 50 && local.x <= 872 && local.y >= 8 && local.y <= 258) {
            e.preventDefault();
            const ratio = clampRatio(local.x);
            dotNetRef.invokeMethodAsync("OnSvgWheelZoom", ratio, e.deltaY);
        }
    };

    svg.addEventListener("pointerdown", onPointerDown);
    svg.addEventListener("pointermove", onPointerMove);
    svg.addEventListener("pointerup", finishSelection);
    svg.addEventListener("pointercancel", finishSelection);
    svg.addEventListener("pointerleave", onPointerLeave);
    svg.addEventListener("wheel", onWheel, { passive: false });
    window.addEventListener("keydown", onKeyDown);

    return {
        dispose() {
            if (rafId) {
                cancelAnimationFrame(rafId);
                rafId = 0;
            }
            svg.style.cursor = "";
            svg.removeEventListener("pointerdown", onPointerDown);
            svg.removeEventListener("pointermove", onPointerMove);
            svg.removeEventListener("pointerup", finishSelection);
            svg.removeEventListener("pointercancel", finishSelection);
            svg.removeEventListener("pointerleave", onPointerLeave);
            svg.removeEventListener("wheel", onWheel);
            window.removeEventListener("keydown", onKeyDown);
        }
    };
}

export function attachCanvasDragReorder(grid, dotNetRef) {
    if (!grid || !dotNetRef) {
        return null;
    }

    let sourceCell = null;
    let sourceId = null;
    let targetCell = null;
    let targetId = null;
    let ghostEl = null;

    const clearTarget = () => {
        if (targetCell) {
            targetCell.classList.remove("is-drag-over");
            targetCell = null;
            targetId = null;
        }
    };

    const removeGhost = () => {
        if (ghostEl) {
            ghostEl.remove();
            ghostEl = null;
        }
    };

    const positionGhost = (x, y) => {
        if (!ghostEl) {
            return;
        }
        ghostEl.style.transform = `translate3d(${Math.round(x + 12)}px, ${Math.round(y - 16)}px, 0)`;
    };

    const onPointerDown = (e) => {
        if (e.button !== 0) {
            return;
        }

        // 仅在按住拖动把手（或工具栏空白处，排除输入框与按钮）时启动组件拖拽。
        const handle = e.target?.closest?.("[data-drag-handle]");
        if (!handle || e.target?.closest?.("input, button")) {
            return;
        }

        const cell = handle.closest("[data-widget-id]");
        if (!cell) {
            return;
        }

        sourceCell = cell;
        sourceId = cell.dataset.widgetId;
        sourceCell.classList.add("is-dragging");

        // 轻量毛玻璃小卡片紧贴鼠标跟随，避免克隆大 DOM 造成卡顿不跟手。
        const titleInput = cell.querySelector(".ls-cell-title-input");
        const label = (titleInput && titleInput.value.trim()) || "移动组件";
        ghostEl = document.createElement("div");
        ghostEl.className = "ls-drag-ghost-glass";
        ghostEl.innerHTML = `<span class="ls-drag-ghost-grip">⋮⋮</span><span class="ls-drag-ghost-name"></span>`;
        ghostEl.querySelector(".ls-drag-ghost-name").textContent = label;
        document.body.appendChild(ghostEl);
        positionGhost(e.clientX, e.clientY);

        grid.setPointerCapture(e.pointerId);
        document.body.style.userSelect = "none";
        e.preventDefault();
    };

    const onPointerMove = (e) => {
        if (!sourceCell) {
            return;
        }

        positionGhost(e.clientX, e.clientY);

        const hit = document.elementsFromPoint(e.clientX, e.clientY)
            .map((el) => el.closest?.("[data-widget-id]"))
            .find((el) => el && el !== sourceCell && grid.contains(el));

        if (hit !== targetCell) {
            clearTarget();
            if (hit) {
                targetCell = hit;
                targetId = hit.dataset.widgetId;
                targetCell.classList.add("is-drag-over");
            }
        }
    };

    const finishDrag = (e) => {
        if (!sourceCell) {
            return;
        }

        const fromId = sourceId;
        const toId = targetId;

        sourceCell.classList.remove("is-dragging");
        sourceCell = null;
        sourceId = null;
        clearTarget();
        removeGhost();

        if (grid.hasPointerCapture(e.pointerId)) {
            grid.releasePointerCapture(e.pointerId);
        }
        document.body.style.userSelect = "";

        if (fromId && toId && fromId !== toId) {
            dotNetRef.invokeMethodAsync("OnWidgetReordered", fromId, toId);
        }
    };

    grid.addEventListener("pointerdown", onPointerDown);
    grid.addEventListener("pointermove", onPointerMove);
    grid.addEventListener("pointerup", finishDrag);
    grid.addEventListener("pointercancel", finishDrag);

    return {
        dispose() {
            removeGhost();
            grid.removeEventListener("pointerdown", onPointerDown);
            grid.removeEventListener("pointermove", onPointerMove);
            grid.removeEventListener("pointerup", finishDrag);
            grid.removeEventListener("pointercancel", finishDrag);
        }
    };
}

export async function copyTextIfNoSelection(text) {
    const selected = window.getSelection()?.toString();
    if (selected && selected.length > 0) {
        return false;
    }

    return copyTextToClipboard(text, false);
}

const workspaceScrollPositions = new Map();

// 自定义画板交互防护与滚动位置记忆：
// 1. 禁止在非输入/非日志区域双击选中文本（仍保留滑动拖选复制数据）；
// 2. 禁止在画板空白处与非日志组件中 Ctrl+A 全选整页，在日志表内 Ctrl+A 仅全选日志表内容；
// 3. 在日志表/字段表内划选文字时，鼠标不小心划出表格区域不再把上方整个画板的内容全部选中；
// 4. 切换页面后再回到当前画板时自动恢复之前的纵向滚动位置。
export function attachWorkspaceSelectionGuard(root, scrollContainer, workspaceId) {
    if (!root) {
        return null;
    }

    let lastPointerTarget = null;
    let activeDragTable = null;
    let clampingSelection = false;

    const onBodyScroll = () => {
        if (scrollContainer && workspaceId) {
            workspaceScrollPositions.set(workspaceId, scrollContainer.scrollTop);
        }
    };

    if (scrollContainer && workspaceId) {
        const savedScrollTop = workspaceScrollPositions.get(workspaceId);
        if (typeof savedScrollTop === "number" && savedScrollTop > 0) {
            scrollContainer.scrollTop = savedScrollTop;
            requestAnimationFrame(() => {
                if (scrollContainer) {
                    scrollContainer.scrollTop = savedScrollTop;
                }
            });
        }
        scrollContainer.addEventListener("scroll", onBodyScroll, { passive: true });
    }

    const isEditable = (el) => {
        if (!el || !(el instanceof Element)) {
            return false;
        }
        return Boolean(el.closest("input, textarea, [contenteditable='true']"));
    };

    const onPointerDown = (e) => {
        const target = e.target instanceof Element ? e.target : null;
        lastPointerTarget = target;
        activeDragTable = target?.closest(".ls-log-table-scroll, .ls-field-table-scroll") ?? null;
    };

    const onPointerUp = () => {
        activeDragTable = null;
    };

    const onSelectionChange = () => {
        if (clampingSelection || !activeDragTable) {
            return;
        }

        const selection = window.getSelection();
        if (!selection || selection.rangeCount === 0 || !selection.anchorNode || !selection.focusNode) {
            return;
        }

        if (!activeDragTable.contains(selection.anchorNode) || activeDragTable.contains(selection.focusNode)) {
            return;
        }

        // 选区终点越出当前表格容器时，按越界方向钳位回容器顶部或底部，避免波及上方组件。
        const pos = activeDragTable.compareDocumentPosition(selection.focusNode);
        clampingSelection = true;
        try {
            if (pos & Node.DOCUMENT_POSITION_PRECEDING) {
                selection.extend(activeDragTable, 0);
            } else if (pos & Node.DOCUMENT_POSITION_FOLLOWING) {
                selection.extend(activeDragTable, activeDragTable.childNodes.length);
            }
        } catch {
            // 节点结构变更时忽略选区钳位异常。
        } finally {
            clampingSelection = false;
        }
    };

    const onMouseDown = (e) => {
        if (e.detail < 2) {
            return;
        }

        const target = e.target instanceof Element ? e.target : null;
        if (isEditable(target) || target?.closest(".ls-log-table-scroll")) {
            return;
        }

        e.preventDefault();
    };

    const onKeyDown = (e) => {
        if (!(e.ctrlKey || e.metaKey) || e.altKey || e.key.toLowerCase() !== "a") {
            return;
        }

        const active = document.activeElement instanceof Element ? document.activeElement : null;
        if (isEditable(active)) {
            return;
        }

        // 仅拦截当前自定义画板内的全选，不影响输入框与日志表本身。
        const logContainer = lastPointerTarget?.closest(".ls-log-table-scroll");
        if (logContainer && root.contains(logContainer)) {
            e.preventDefault();
            const selection = window.getSelection();
            if (selection) {
                selection.removeAllRanges();
                const range = document.createRange();
                range.selectNodeContents(logContainer);
                selection.addRange(range);
            }
            return;
        }

        e.preventDefault();
    };

    root.addEventListener("pointerdown", onPointerDown, true);
    root.addEventListener("mousedown", onMouseDown);
    window.addEventListener("pointerup", onPointerUp, true);
    window.addEventListener("pointercancel", onPointerUp, true);
    document.addEventListener("selectionchange", onSelectionChange);
    window.addEventListener("keydown", onKeyDown);

    return {
        dispose() {
            if (scrollContainer) {
                scrollContainer.removeEventListener("scroll", onBodyScroll);
            }
            root.removeEventListener("pointerdown", onPointerDown, true);
            root.removeEventListener("mousedown", onMouseDown);
            window.removeEventListener("pointerup", onPointerUp, true);
            window.removeEventListener("pointercancel", onPointerUp, true);
            document.removeEventListener("selectionchange", onSelectionChange);
            window.removeEventListener("keydown", onKeyDown);
        }
    };
}

export function captureWorkspaceScrollTop(element) {
    const body = element?.closest(".ls-custom-ws-body");
    return body ? body.scrollTop : 0;
}

export function restoreWorkspaceScrollTop(element, scrollTop) {
    const body = element?.closest(".ls-custom-ws-body");
    if (!body || typeof scrollTop !== "number") {
        return;
    }

    body.scrollTop = scrollTop;
    requestAnimationFrame(() => {
        body.scrollTop = scrollTop;
    });
}

// 自定义日志表表头右侧边缘拖拽调整列宽，松手后回调 Blazor 持久化保存。
export function attachTableColumnResize(container, dotNetRef) {
    if (!container || !dotNetRef) {
        return null;
    }

    let activeResizer = null;
    let activeTh = null;
    let colIndex = -1;
    let startX = 0;
    let startWidth = 0;
    let lastWidth = 0;

    const onPointerDown = (e) => {
        const resizer = e.target instanceof Element ? e.target.closest(".ls-col-resizer") : null;
        if (!resizer || !container.contains(resizer)) {
            return;
        }

        const th = resizer.closest("th");
        if (!th) {
            return;
        }

        activeResizer = resizer;
        activeTh = th;
        colIndex = Number(resizer.dataset.colIndex ?? -1);
        startX = e.clientX;
        startWidth = Math.round(th.getBoundingClientRect().width);
        lastWidth = startWidth;

        resizer.setPointerCapture(e.pointerId);
        resizer.classList.add("is-resizing");
        document.body.style.cursor = "col-resize";
        document.body.style.userSelect = "none";
        e.preventDefault();
        e.stopPropagation();
    };

    const onPointerMove = (e) => {
        if (!activeTh) {
            return;
        }

        const nextWidth = Math.max(48, Math.min(600, Math.round(startWidth + (e.clientX - startX))));
        lastWidth = nextWidth;
        activeTh.style.width = `${nextWidth}px`;
        activeTh.style.minWidth = `${nextWidth}px`;
    };

    const finishResize = (e) => {
        if (!activeResizer) {
            return;
        }

        const targetIndex = colIndex;
        const targetWidth = lastWidth;
        if (activeResizer.hasPointerCapture(e.pointerId)) {
            activeResizer.releasePointerCapture(e.pointerId);
        }
        activeResizer.classList.remove("is-resizing");
        activeResizer = null;
        activeTh = null;
        colIndex = -1;
        document.body.style.cursor = "";
        document.body.style.userSelect = "";

        if (targetIndex >= 0 && targetWidth >= 48) {
            dotNetRef.invokeMethodAsync("OnColumnResized", targetIndex, targetWidth);
        }
    };

    container.addEventListener("pointerdown", onPointerDown);
    container.addEventListener("pointermove", onPointerMove);
    container.addEventListener("pointerup", finishResize);
    container.addEventListener("pointercancel", finishResize);

    return {
        dispose() {
            container.removeEventListener("pointerdown", onPointerDown);
            container.removeEventListener("pointermove", onPointerMove);
            container.removeEventListener("pointerup", finishResize);
            container.removeEventListener("pointercancel", finishResize);
        }
    };
}

// 全局现代主题化 Tooltip：自动接管所有原生 title 属性，彻底屏蔽浏览器丑陋原生提示框，
// 并跟随当前 8 套主题配色、圆角阴影与屏幕边缘自动防裁切。
function installGlobalTooltips() {
    if (typeof window === "undefined" || window.__lsTooltipsInstalled) {
        return;
    }
    window.__lsTooltipsInstalled = true;

    let tipEl = null;
    let currentHost = null;
    let showTimer = 0;

    const ensureTipEl = () => {
        if (tipEl && tipEl.isConnected) {
            return tipEl;
        }

        const container = document.querySelector(".ls-app-shell") || document.body;
        tipEl = document.createElement("div");
        tipEl.className = "ls-global-tooltip";
        tipEl.setAttribute("role", "tooltip");
        container.appendChild(tipEl);
        return tipEl;
    };

    const hideTip = () => {
        if (showTimer) {
            window.clearTimeout(showTimer);
            showTimer = 0;
        }
        currentHost = null;
        if (tipEl) {
            tipEl.classList.remove("is-visible");
        }
    };

    const positionAndShow = (target, text) => {
        const el = ensureTipEl();
        el.textContent = text;
        el.classList.remove("is-visible");
        el.style.left = "-9999px";
        el.style.top = "-9999px";

        const rect = target.getBoundingClientRect();
        const tipRect = el.getBoundingClientRect();
        const margin = 8;

        // 默认显示在目标上方，若上方空间不足则自动翻到下方。
        let top = rect.top - tipRect.height - margin;
        if (top < 6) {
            top = rect.bottom + margin;
        }
        if (top + tipRect.height > window.innerHeight - 6) {
            top = Math.max(6, window.innerHeight - tipRect.height - 6);
        }

        let left = rect.left + (rect.width - tipRect.width) / 2;
        left = Math.max(8, Math.min(window.innerWidth - tipRect.width - 8, left));

        el.style.left = `${Math.round(left)}px`;
        el.style.top = `${Math.round(top)}px`;
        el.classList.add("is-visible");
    };

    document.addEventListener("mouseover", (e) => {
        const el = e.target instanceof Element ? e.target.closest("[title], [data-ls-tip]") : null;
        if (!el) {
            if (currentHost) {
                hideTip();
            }
            return;
        }

        // 若 Blazor 动态更新了 title，同步刷新到 data-ls-tip 并移除原生 title 阻止系统弹窗。
        const nativeTitle = el.getAttribute("title");
        if (nativeTitle) {
            el.setAttribute("data-ls-tip", nativeTitle);
            el.removeAttribute("title");
        }

        const text = el.getAttribute("data-ls-tip")?.trim();
        if (!text) {
            hideTip();
            return;
        }

        if (currentHost === el) {
            return;
        }

        hideTip();
        currentHost = el;
        showTimer = window.setTimeout(() => {
            if (currentHost === el && el.isConnected) {
                positionAndShow(el, text);
            }
        }, 260);
    }, true);

    document.addEventListener("mouseout", (e) => {
        if (!currentHost) {
            return;
        }

        const related = e.relatedTarget instanceof Element ? e.relatedTarget : null;
        if (!related || !currentHost.contains(related)) {
            hideTip();
        }
    }, true);

    window.addEventListener("pointerdown", hideTip, true);
    window.addEventListener("wheel", hideTip, { passive: true, capture: true });
    window.addEventListener("keydown", hideTip, true);
    window.addEventListener("blur", hideTip);
}

installGlobalTooltips();

/**
 * 接管 Ctrl+F / Cmd+F，阻止 WebView2 原生固定在右上角的简陋搜索框弹出：
 * - 若焦点/当前页面在自定义日志表内，直接聚焦日志表增强搜索框；
 * - 若当前在终端页，回调 TerminalView 打开可自由拖动的浮动搜索框。
 */
export function attachCtrlFInterceptor(dotNetRef, terminalRoot) {
    if (!dotNetRef) {
        return null;
    }

    const onKeyDown = (e) => {
        if (!(e.ctrlKey || e.metaKey) || e.altKey || e.key.toLowerCase() !== "f") {
            return;
        }

        // 先检查是否处于某个自定义日志表内（或终端页当前隐藏而日志表可见）。
        const activeLogWidget = document.activeElement instanceof Element
            ? document.activeElement.closest(".ls-log-table-widget")
            : null;
        if (activeLogWidget) {
            const logInput = activeLogWidget.querySelector(".ls-log-search-input");
            if (logInput instanceof HTMLInputElement) {
                e.preventDefault();
                e.stopPropagation();
                logInput.focus();
                logInput.select();
                return;
            }
        }

        const isTerminalVisible = terminalRoot instanceof Element &&
            !terminalRoot.closest(".ls-pane-hidden");

        if (isTerminalVisible) {
            e.preventDefault();
            e.stopPropagation();
            dotNetRef.invokeMethodAsync("OnCtrlFRequested");
            return;
        }

        // 若不在终端页但页面上存在可见日志表，聚焦第一个可见日志表搜索框。
        const visibleLogInput = document.querySelector(".ls-pane:not(.ls-pane-hidden) .ls-log-search-input");
        if (visibleLogInput instanceof HTMLInputElement) {
            e.preventDefault();
            e.stopPropagation();
            visibleLogInput.focus();
            visibleLogInput.select();
        }
    };

    window.addEventListener("keydown", onKeyDown, true);
    return {
        dispose() {
            window.removeEventListener("keydown", onKeyDown, true);
        }
    };
}

/**
 * 二进制协议 2.0 编辑器：基于 Pointer Events 的无禁止光标拖拽排序与跨层级嵌套。
 * 彻底替代 HTML5 原生 draggable，消除 Windows/WebView2 下闪现系统 🚫 光标与模糊拖影的问题。
 */
export function attachBinaryTreeDrag(root, dotNetRef) {
    if (!(root instanceof Element) || !dotNetRef) {
        return null;
    }

    let pending = null;
    let dragging = false;
    let ghost = null;
    let currentTargetEl = null;

    const clearTargetHighlight = () => {
        if (currentTargetEl) {
            delete currentTargetEl.dataset.btDragOver;
            currentTargetEl = null;
        }
    };

    const cleanup = () => {
        window.removeEventListener("pointermove", onPointerMove, true);
        window.removeEventListener("pointerup", onPointerUp, true);
        window.removeEventListener("pointercancel", onPointerCancel, true);
        window.removeEventListener("keydown", onKeyDown, true);

        if (pending && pending.sourceEl) {
            delete pending.sourceEl.dataset.btDragging;
        }

        clearTargetHighlight();
        document.body.classList.remove("ls-bt-is-dragging-body");

        if (ghost && ghost.parentNode) {
            ghost.parentNode.removeChild(ghost);
        }

        ghost = null;
        pending = null;
        dragging = false;
    };

    const suppressNextClick = () => {
        const handler = (ev) => {
            ev.preventDefault();
            ev.stopPropagation();
        };
        window.addEventListener("click", handler, { capture: true, once: true });
        window.setTimeout(() => window.removeEventListener("click", handler, true), 120);
    };

    const createGhost = (label, meta) => {
        const el = document.createElement("div");
        el.className = "ls-bt-drag-ghost";
        const titleEl = document.createElement("span");
        titleEl.className = "ls-bt-drag-ghost-title";
        titleEl.textContent = label || "节点";
        el.appendChild(titleEl);
        if (meta) {
            const metaEl = document.createElement("span");
            metaEl.className = "ls-bt-drag-ghost-meta ls-mono";
            metaEl.textContent = meta;
            el.appendChild(metaEl);
        }
        document.body.appendChild(el);
        return el;
    };

    const moveGhost = (clientX, clientY) => {
        if (!ghost) {
            return;
        }
        ghost.style.transform = `translate3d(${Math.round(clientX + 12)}px, ${Math.round(clientY + 12)}px, 0)`;
    };

    const updateHitTarget = (clientX, clientY) => {
        const hit = document.elementFromPoint(clientX, clientY);
        const candidate = hit instanceof Element ? hit.closest("[data-bt-node-id]") : null;
        const validTarget = candidate &&
            root.contains(candidate) &&
            pending &&
            candidate.dataset.btNodeId !== pending.sourceId
            ? candidate
            : null;

        if (validTarget !== currentTargetEl) {
            clearTargetHighlight();
            if (validTarget) {
                validTarget.dataset.btDragOver = "true";
                currentTargetEl = validTarget;
            }
        }
    };

    const onPointerMove = (e) => {
        if (!pending) {
            return;
        }

        if (!dragging) {
            const dist = Math.hypot(e.clientX - pending.startX, e.clientY - pending.startY);
            if (dist < 5) {
                return;
            }

            dragging = true;
            document.body.classList.add("ls-bt-is-dragging-body");
            pending.sourceEl.dataset.btDragging = "true";
            ghost = createGhost(pending.label, pending.meta);
        }

        e.preventDefault();
        moveGhost(e.clientX, e.clientY);
        updateHitTarget(e.clientX, e.clientY);
    };

    const onPointerUp = (e) => {
        if (!pending) {
            return;
        }

        const wasDragging = dragging;
        const sourceId = pending.sourceId;
        const targetId = currentTargetEl ? currentTargetEl.dataset.btNodeId : null;
        const allowNest = currentTargetEl ? currentTargetEl.dataset.btAllowNest === "true" : false;

        cleanup();

        if (wasDragging) {
            e.preventDefault();
            suppressNextClick();
            if (sourceId && targetId && sourceId !== targetId) {
                dotNetRef.invokeMethodAsync("OnPointerDropAsync", sourceId, targetId, allowNest);
            }
        }
    };

    const onPointerCancel = () => {
        cleanup();
    };

    const onKeyDown = (e) => {
        if (e.key === "Escape" && pending) {
            cleanup();
        }
    };

    const onPointerDown = (e) => {
        if (e.button !== 0) {
            return;
        }

        const target = e.target instanceof Element ? e.target : null;
        if (!target || target.closest("button, input, select, textarea, a")) {
            return;
        }

        const item = target.closest("[data-bt-node-id]");
        if (!item || !root.contains(item)) {
            return;
        }

        const sourceId = item.dataset.btNodeId;
        if (!sourceId) {
            return;
        }

        pending = {
            sourceId,
            sourceEl: item,
            label: item.dataset.btDragLabel || "",
            meta: item.dataset.btDragMeta || "",
            startX: e.clientX,
            startY: e.clientY
        };

        window.addEventListener("pointermove", onPointerMove, true);
        window.addEventListener("pointerup", onPointerUp, true);
        window.addEventListener("pointercancel", onPointerCancel, true);
        window.addEventListener("keydown", onKeyDown, true);
    };

    const onRootKeyDown = (e) => {
        const target = e.target instanceof Element ? e.target : null;
        if (target && target.closest("input, textarea, select, [contenteditable='true']")) {
            return;
        }

        if (e.key === "Delete" && !e.ctrlKey && !e.metaKey && !e.altKey) {
            e.preventDefault();
            dotNetRef.invokeMethodAsync("OnShortcutDeleteAsync");
            return;
        }

        if ((e.ctrlKey || e.metaKey) && !e.altKey) {
            const lower = e.key.toLowerCase();
            if (lower === "c") {
                const sel = window.getSelection();
                if (sel && !sel.isCollapsed) {
                    return;
                }
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnShortcutCopyAsync");
            } else if (lower === "v") {
                e.preventDefault();
                dotNetRef.invokeMethodAsync("OnShortcutPasteAsync");
            }
        }
    };

    root.addEventListener("pointerdown", onPointerDown);
    root.addEventListener("keydown", onRootKeyDown);
    return {
        dispose() {
            cleanup();
            root.removeEventListener("pointerdown", onPointerDown);
            root.removeEventListener("keydown", onRootKeyDown);
        }
    };
}

export function scrollBinaryTreeItemIntoView(root, selector) {
    if (!(root instanceof Element) || !selector) {
        return;
    }

    const target = root.querySelector(selector);
    if (target instanceof Element) {
        target.scrollIntoView({ behavior: "smooth", block: "nearest" });
    }
}

export function positionFixedSelectMenu(triggerEl, menuEl, preferUpward) {
    if (!(triggerEl instanceof Element) || !(menuEl instanceof HTMLElement)) {
        return;
    }

    const rect = triggerEl.getBoundingClientRect();
    const pad = 10;
    const spaceBelow = window.innerHeight - rect.bottom - pad;
    const spaceAbove = rect.top - pad;
    const openUp = Boolean(preferUpward) || (spaceBelow < 180 && spaceAbove > spaceBelow);

    const minW = Math.max(rect.width, 160);
    menuEl.style.position = "fixed";
    menuEl.style.zIndex = "9999";
    menuEl.style.minWidth = `${Math.round(minW)}px`;
    menuEl.style.width = "max-content";
    menuEl.style.maxWidth = `${Math.min(420, window.innerWidth - 16)}px`;
    menuEl.style.right = "auto";

    const menuWidth = Math.min(Math.max(menuEl.offsetWidth || minW, minW), window.innerWidth - 16);
    const left = Math.max(8, Math.min(rect.left, window.innerWidth - menuWidth - 8));
    menuEl.style.left = `${Math.round(left)}px`;

    if (openUp) {
        menuEl.style.top = "auto";
        menuEl.style.bottom = `${Math.round(window.innerHeight - rect.top + 4)}px`;
        menuEl.style.maxHeight = `${Math.max(120, Math.min(300, Math.floor(spaceAbove)))}px`;
    } else {
        menuEl.style.bottom = "auto";
        menuEl.style.top = `${Math.round(rect.bottom + 4)}px`;
        menuEl.style.maxHeight = `${Math.max(120, Math.min(300, Math.floor(spaceBelow)))}px`;
    }
}
