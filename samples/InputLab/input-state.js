"use strict";

(function () {
    const eventTypes = Object.freeze([
        "pointerdown", "pointermove", "pointerup", "pointercancel",
        "gotpointercapture", "lostpointercapture", "click", "dblclick", "contextmenu",
        "wheel", "keydown", "keyup", "beforeinput", "input",
        "compositionstart", "compositionupdate", "compositionend",
        "focusin", "focusout", "focus", "blur"
    ]);
    const targets = new Set(["click-target", "drag-pad", "scroll-box", "text-input", "window"]);
    const numericFields = [
        "pointerId", "clientX", "clientY", "button", "buttons",
        "pressure", "deltaX", "deltaY", "deltaMode", "detail"
    ];
    const booleanFields = ["repeat", "ctrlKey", "shiftKey", "altKey", "metaKey"];

    function createRecorder(limit = 200) {
        if (!Number.isInteger(limit) || limit < 1 || limit > 2000) {
            throw new RangeError("Event history limit must be an integer from 1 to 2000.");
        }
        let eventCount = 0;
        let buttonActivations = 0;
        const counts = {};
        const activePointers = new Set();
        const recentEvents = [];

        function record(event, targetId, elapsedMs) {
            if (!event || !eventTypes.includes(event.type)) {
                throw new TypeError("An observed InputLab event type is required.");
            }
            if (!targets.has(targetId)) {
                throw new TypeError("An explicit InputLab target is required.");
            }
            if (!Number.isFinite(elapsedMs) || elapsedMs < 0) {
                throw new RangeError("Event time must be nonnegative elapsed milliseconds.");
            }
            const isPointer = event.type.includes("pointer");
            if (isPointer && !Number.isInteger(event.pointerId)) {
                throw new TypeError("Pointer events require an integer pointer ID.");
            }

            const entry = {
                sequence: eventCount + 1,
                type: event.type,
                targetId,
                elapsedMs,
                isTrusted: typeof event.isTrusted === "boolean" ? event.isTrusted : null
            };
            for (const field of numericFields) {
                if (typeof event[field] === "number" && Number.isFinite(event[field])) {
                    entry[field] = event[field];
                }
            }
            for (const field of booleanFields) {
                if (typeof event[field] === "boolean") {
                    entry[field] = event[field];
                }
            }
            if (isPointer) {
                entry.pointerType = ["mouse", "touch", "pen"].includes(event.pointerType)
                    ? event.pointerType : "unknown";
            }

            eventCount++;
            counts[event.type] = (counts[event.type] || 0) + 1;
            if (event.type === "click" && targetId === "click-target") {
                buttonActivations++;
            }
            if (event.type === "pointerdown") {
                activePointers.add(event.pointerId);
            } else if (["pointerup", "pointercancel", "lostpointercapture"].includes(event.type)) {
                activePointers.delete(event.pointerId);
            } else if (event.type === "blur") {
                activePointers.clear();
            }
            recentEvents.push(entry);
            if (recentEvents.length > limit) {
                recentEvents.shift();
            }
            return { ...entry };
        }

        function snapshot() {
            return {
                schemaVersion: 1,
                eventCount,
                buttonActivations,
                counts: { ...counts },
                activePointerIds: [...activePointers].sort((a, b) => a - b),
                recentEvents: recentEvents.map(entry => ({ ...entry }))
            };
        }

        return { record, snapshot, hasPointer: id => activePointers.has(id) };
    }

    const api = Object.freeze({ eventTypes, createRecorder });
    if (typeof module !== "undefined" && module.exports) {
        module.exports = api;
    } else {
        globalThis.InputLabState = api;
    }
})();
