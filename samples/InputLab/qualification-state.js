"use strict";

(function () {
    const samples = Object.freeze({ key: "a", ime: "\u4e2d\u6587\u8f93\u5165\u6d4b\u8bd5" });
    const cases = Object.freeze([
        { id: "click-count", label: "Button activations", counted: true, referenceCount: 1000, requirements: ["FR-03"], instructions: "Activate the count button the expected number of times. Check that no desktop icon or other app also acted." },
        { id: "key-count", label: "A key presses", counted: true, referenceCount: 1000, requirements: ["FR-03", "FR-04"], instructions: "In the text field, press and release A without modifiers, repeats or IME." },
        { id: "drag-release", label: "Drag outside pad", counted: true, referenceCount: 50, requirements: ["FR-05"], instructions: "Start in the pad, move outside it, then release or allow cancellation. This does not qualify cross-monitor input." },
        { id: "wheel-directions", label: "Wheel directions", counted: false, referenceCount: null, requirements: ["FR-06"], instructions: "Scroll down, up, right and left in the scroll area. Both wheel input and actual scrolling must be observed." },
        { id: "ime-commit", label: "IME commit", counted: false, referenceCount: null, requirements: ["FR-04"], instructions: "Use an IME to compose and commit the displayed sample into the empty text field." },
        { id: "ime-cancel", label: "IME cancel", counted: false, referenceCount: null, requirements: ["FR-04"], instructions: "Begin one composition in the empty text field, then cancel without committing. Finish with the field empty." }
    ].map(value => Object.freeze({ ...value, requirements: Object.freeze(value.requirements) })));
    const contextValues = Object.freeze({
        session: Object.freeze(["Unspecified", "Local", "Remote"]),
        backend: Object.freeze(["Unspecified", "Browser", "PreviewWindow", "DesktopOverlay", "WorkerWExperimental"]),
        windowPolicy: Object.freeze(["Unspecified", "Ordinary", "DesktopCompanion", "DesktopAnchoredExperimental"]),
        layout: Object.freeze(["Unspecified", "SelectedDisplay", "SpanDisplays"]),
        iconLayer: Object.freeze(["Unspecified", "AboveIcons", "BehindIcons", "PerDisplay"]),
        interaction: Object.freeze(["Unspecified", "Focused", "Passive"]),
        device: Object.freeze(["Unspecified", "MouseKeyboard", "Touch", "Pen", "Synthetic"])
    });
    const clone = value => structuredClone(value);
    const definition = id => cases.find(value => value.id === id);

    function createTrials(historyLimit = 50) {
        if (!Number.isInteger(historyLimit) || historyLimit < 1 || historyLimit > 100) {
            throw new RangeError("Trial history limit must be an integer from 1 to 100.");
        }
        let current = null;
        let nextId = 1;
        let discardedTrials = 0;
        const history = [];

        function requireRunning() {
            if (!current || current.state !== "running") throw new RangeError("Start a trial before recording or finishing it.");
        }

        function validateTime(now) {
            if (!Number.isFinite(now) || now < 0 || (current && now < current.lastEventMs)) {
                throw new RangeError("Trial time must be finite, nonnegative, and monotonic.");
            }
        }

        function start(config, now, scrollPosition = { left: 0, top: 0 }) {
            if (current?.state === "running") throw new RangeError("Finish or cancel the active trial before starting another.");
            const selected = definition(config?.caseId);
            if (!selected) throw new TypeError("Select a known input trial.");
            if (!Number.isFinite(now) || now < 0) throw new RangeError("Trial start time is invalid.");
            if (selected.counted) {
                if (!Number.isInteger(config.expectedActions) || config.expectedActions < 1 || config.expectedActions > 10000) {
                    throw new RangeError("Expected actions must be an integer from 1 to 10000.");
                }
            } else if (config.expectedActions != null) {
                throw new TypeError("This trial has no action-count target.");
            }
            if (!Number.isFinite(scrollPosition.left) || !Number.isFinite(scrollPosition.top)) {
                throw new TypeError("Initial scroll coordinates must be finite.");
            }
            const context = {};
            for (const [key, allowed] of Object.entries(contextValues)) {
                const value = config.context?.[key] ?? "Unspecified";
                if (!allowed.includes(value)) throw new TypeError("Trial context must use the listed choices.");
                context[key] = value;
            }
            current = {
                id: nextId++, caseId: selected.id, state: "running", startedAtMs: now, lastEventMs: now,
                expectedActions: selected.counted ? config.expectedActions : null, context,
                evidence: { trustedEvents: 0, syntheticEvents: 0, unknownTrustEvents: 0 },
                observed: {
                    activations: 0, keyDowns: 0, keyUps: 0, repeatDowns: 0, unexpectedKeySamples: 0,
                    unknownKeySamples: 0, unknownRepeatFlags: 0, modifierEvents: 0, unmatchedKeyUps: 0, overlappingKeyDowns: 0,
                    pointerStarts: 0, pointerReleases: 0, pointerCancellations: 0, movedGestures: 0,
                    pointerTypes: { mouse: 0, touch: 0, pen: 0, unknown: 0 },
                    gesturesOutsidePad: 0, duplicatePointerStarts: 0, unmatchedPointerEnds: 0, unknownPadBounds: 0,
                    compositionsStarted: 0, compositionsEnded: 0, compositionUpdates: 0,
                    nonemptyCompositionEnds: 0, emptyCompositionEnds: 0, unknownCompositionEnds: 0,
                    duplicateCompositionStarts: 0, unmatchedCompositionEnds: 0, inputEvents: 0,
                    wheel: { right: 0, left: 0, down: 0, up: 0 },
                    scroll: { right: 0, left: 0, down: 0, up: 0 }
                },
                heldKeys: 0, pointers: new Map(), endedPointers: new Set(), composing: false,
                scrollPosition: { left: scrollPosition.left, top: scrollPosition.top }
            };
        }

        function observe(entry, details = {}) {
            requireRunning();
            if (!entry || typeof entry.type !== "string") throw new TypeError("A normalized event record is required.");
            validateTime(entry.elapsedMs);
            if (entry.type === "blur" && entry.targetId === "window") {
                interrupt("WindowBlur", entry.elapsedMs);
                return;
            }
            const id = current.caseId;
            const pointerEvent = id === "drag-release" && entry.type.includes("pointer") &&
                (entry.targetId === "drag-pad" || current.pointers.has(entry.pointerId));
            const relevant =
                (id === "click-count" && entry.type === "click" && entry.targetId === "click-target") ||
                (id === "key-count" && ["keydown", "keyup"].includes(entry.type) && entry.targetId === "text-input") ||
                pointerEvent ||
                (id === "wheel-directions" && entry.type === "wheel" && entry.targetId === "scroll-box") ||
                (id.startsWith("ime-") && ["compositionstart", "compositionupdate", "compositionend", "input"].includes(entry.type) && entry.targetId === "text-input");
            if (!relevant) { current.lastEventMs = entry.elapsedMs; return; }
            if (pointerEvent && !Number.isInteger(entry.pointerId)) throw new TypeError("Pointer trial records need an integer ID.");
            if (entry.type === "wheel" && (!Number.isFinite(entry.deltaX) || !Number.isFinite(entry.deltaY))) {
                throw new TypeError("Wheel trial records need finite deltas.");
            }
            current.lastEventMs = entry.elapsedMs;
            const evidence = current.evidence;
            if (entry.isTrusted === true) evidence.trustedEvents++;
            else if (entry.isTrusted === false) evidence.syntheticEvents++;
            else evidence.unknownTrustEvents++;
            const observed = current.observed;
            if (id === "click-count") observed.activations++;
            if (id === "key-count") {
                if (entry.ctrlKey || entry.altKey || entry.shiftKey || entry.metaKey) observed.modifierEvents++;
                if (details.matchesKeySample === false) observed.unexpectedKeySamples++;
                else if (details.matchesKeySample !== true) observed.unknownKeySamples++;
                if (entry.type === "keydown") {
                    if (typeof entry.repeat !== "boolean") observed.unknownRepeatFlags++;
                    if (entry.repeat === true) observed.repeatDowns++;
                    else {
                        if (current.heldKeys) observed.overlappingKeyDowns++;
                        observed.keyDowns++;
                        current.heldKeys++;
                    }
                } else {
                    observed.keyUps++;
                    if (current.heldKeys > 0) current.heldKeys--;
                    else observed.unmatchedKeyUps++;
                }
            }
            if (pointerEvent) {
                const pointer = current.pointers.get(entry.pointerId);
                if (entry.type === "pointerdown") {
                    observed.pointerStarts++;
                    const pointerType = ["mouse", "touch", "pen"].includes(entry.pointerType) ? entry.pointerType : "unknown";
                    observed.pointerTypes[pointerType]++;
                    if (pointer) observed.duplicatePointerStarts++;
                    else {
                        if (current.pointers.size >= 64) {
                            interrupt("PointerLimitExceeded", entry.elapsedMs);
                            return;
                        }
                        current.endedPointers.delete(entry.pointerId);
                        current.pointers.set(entry.pointerId, { moved: false, outside: false });
                    }
                } else if (entry.type === "pointermove" && pointer) {
                    pointer.moved = true;
                    if (details.outsidePad === true) pointer.outside = true;
                    else if (details.outsidePad !== false) observed.unknownPadBounds++;
                } else if (["pointerup", "pointercancel", "lostpointercapture"].includes(entry.type)) {
                    if (pointer) {
                        if (entry.type === "pointerup") observed.pointerReleases++;
                        else observed.pointerCancellations++;
                        if (pointer.moved) observed.movedGestures++;
                        if (pointer.outside) observed.gesturesOutsidePad++;
                        current.pointers.delete(entry.pointerId);
                        current.endedPointers.add(entry.pointerId);
                        if (current.endedPointers.size > 64) current.endedPointers.delete(current.endedPointers.values().next().value);
                    } else if (entry.type !== "lostpointercapture" && !current.endedPointers.has(entry.pointerId)) {
                        observed.unmatchedPointerEnds++;
                    }
                }
            }
            if (id === "wheel-directions") {
                if (entry.deltaX > 0) observed.wheel.right++;
                if (entry.deltaX < 0) observed.wheel.left++;
                if (entry.deltaY > 0) observed.wheel.down++;
                if (entry.deltaY < 0) observed.wheel.up++;
            }
            if (id.startsWith("ime-")) {
                if (entry.type === "compositionstart") {
                    observed.compositionsStarted++;
                    if (current.composing) observed.duplicateCompositionStarts++;
                    current.composing = true;
                } else if (entry.type === "compositionupdate") observed.compositionUpdates++;
                else if (entry.type === "compositionend") {
                    observed.compositionsEnded++;
                    if (!current.composing) observed.unmatchedCompositionEnds++;
                    current.composing = false;
                    if (details.compositionEndNonempty === true) observed.nonemptyCompositionEnds++;
                    else if (details.compositionEndNonempty === false) observed.emptyCompositionEnds++;
                    else observed.unknownCompositionEnds++;
                } else if (entry.type === "input") observed.inputEvents++;
            }
        }

        function observeScroll(left, top, now) {
            requireRunning();
            validateTime(now);
            if (!Number.isFinite(left) || !Number.isFinite(top)) throw new TypeError("Scroll coordinates must be finite.");
            if (current.caseId !== "wheel-directions") return;
            const previous = current.scrollPosition;
            if (left > previous.left) current.observed.scroll.right++;
            if (left < previous.left) current.observed.scroll.left++;
            if (top > previous.top) current.observed.scroll.down++;
            if (top < previous.top) current.observed.scroll.up++;
            current.scrollPosition = { left, top };
            current.lastEventMs = now;
        }

        function observedSnapshot() {
            return {
                ...clone(current.observed), heldKeys: current.heldKeys, activePointers: current.pointers.size,
                compositionActive: current.composing
            };
        }

        function complete(state, now, operator = {}, textValue = "", reason = null) {
            requireRunning();
            validateTime(now);
            const selected = definition(current.caseId);
            const observed = observedSnapshot();
            const issues = [];
            let mismatch = false;
            const issue = (code, isMismatch = false) => { issues.push(code); mismatch ||= isMismatch; };
            const equalCount = (value, expected, code) => {
                if (value !== expected) issue(code, value > expected);
            };
            let sampleMatches = null;
            if (state === "finished") {
                switch (current.caseId) {
                    case "click-count":
                        equalCount(observed.activations, current.expectedActions, "ActivationCount");
                        break;
                    case "key-count":
                        equalCount(observed.keyDowns, current.expectedActions, "KeyDownCount");
                        equalCount(observed.keyUps, current.expectedActions, "KeyUpCount");
                        if (observed.heldKeys) issue("UnreleasedKeys");
                        if (observed.repeatDowns) issue("UnexpectedKeyRepeat", true);
                        if (observed.modifierEvents || observed.unexpectedKeySamples || observed.unmatchedKeyUps || observed.overlappingKeyDowns)
                            issue("UnexpectedKeySequence", true);
                        if (observed.unknownKeySamples || observed.unknownRepeatFlags) issue("KeySampleNotObserved");
                        break;
                    case "drag-release":
                        equalCount(observed.pointerStarts, current.expectedActions, "PointerStartCount");
                        equalCount(observed.pointerReleases + observed.pointerCancellations, current.expectedActions, "PointerEndCount");
                        equalCount(observed.movedGestures, current.expectedActions, "GestureMoveCount");
                        equalCount(observed.gesturesOutsidePad, current.expectedActions, "PadExitCount");
                        if (observed.activePointers) issue("UnreleasedPointers");
                        if (observed.duplicatePointerStarts || observed.unmatchedPointerEnds) issue("UnexpectedPointerSequence", true);
                        if (observed.unknownPadBounds) issue("PadBoundsNotObserved");
                        break;
                    case "wheel-directions":
                        if (Object.values(observed.wheel).some(count => count === 0)) issue("WheelDirectionsMissing");
                        if (Object.values(observed.scroll).some(count => count === 0)) issue("ScrollDirectionsMissing");
                        break;
                    default:
                        if (!observed.compositionsStarted || !observed.compositionsEnded || observed.compositionActive) issue("CompositionIncomplete");
                        if (observed.duplicateCompositionStarts || observed.unmatchedCompositionEnds ||
                            (current.caseId === "ime-cancel" && observed.compositionsStarted > 1))
                            issue("UnexpectedCompositionSequence", true);
                        if (observed.unknownCompositionEnds) issue("CompositionEndNotObserved");
                        sampleMatches = current.caseId === "ime-commit" ? textValue === samples.ime : textValue === "";
                        if (!sampleMatches) issue("ExpectedTextMismatch", true);
                        if (current.caseId === "ime-commit" && !observed.nonemptyCompositionEnds) issue("CommitNotObserved");
                        if (current.caseId === "ime-cancel" && observed.nonemptyCompositionEnds) issue("UnexpectedCommit", true);
                        break;
                }
            }
            const result = {
                schemaVersion: 1, experiment: "E02A", trialId: current.id, caseId: current.caseId,
                requirements: [...selected.requirements], state,
                startedAtMs: current.startedAtMs, finishedAtMs: now, elapsedMs: now - current.startedAtMs,
                expectedActions: current.expectedActions, referenceActionCount: selected.referenceCount,
                referenceCountReached: selected.referenceCount === null ? null :
                    state === "finished" && issues.length === 0 && current.expectedActions >= selected.referenceCount,
                sampleId: current.caseId.startsWith("ime-") ? "cjk-basic-v1" : current.caseId === "key-count" ? "latin-a" : null,
                sampleMatches, observed, context: { source: "operator-declared-not-detected", ...current.context },
                eventEvidence: { ...current.evidence, isTrustedProvesPhysicalInput: false },
                operatorDeclarations: {
                    actionsPerformedManually: operator.actionsPerformedManually === true,
                    externalTargetsUnaffected: operator.externalTargetsUnaffected === true
                },
                comparison: state !== "finished" ? state : issues.length ? (mismatch ? "mismatch" : "incomplete") : "match",
                issues: state === "finished" ? issues : [reason],
                nativeQualification: "pending-separate-manual-review"
            };
            current.state = state;
            current.lastEventMs = now;
            history.push(result);
            if (history.length > historyLimit) { history.shift(); discardedTrials++; }
            return clone(result);
        }

        function finish(now, operator = {}, textValue = "") {
            if (typeof textValue !== "string") throw new TypeError("Text comparison requires a local string value.");
            return complete("finished", now, operator, textValue);
        }

        function interrupt(reason, now) {
            if (!["WindowBlur", "PageHidden", "PointerLimitExceeded", "InvalidObservation"].includes(reason)) {
                throw new TypeError("Unknown trial interruption.");
            }
            return complete("interrupted", now, {}, "", reason);
        }

        function cancel(now) { return complete("cancelled", now, {}, "", "OperatorCancelled"); }
        function snapshot() {
            return {
                schemaVersion: 1, experiment: "E02A", historyLimit, discardedTrials,
                current: current?.state === "running" ? {
                    trialId: current.id, caseId: current.caseId, state: current.state,
                    startedAtMs: current.startedAtMs, expectedActions: current.expectedActions,
                    context: { source: "operator-declared-not-detected", ...current.context },
                    observed: observedSnapshot(), eventEvidence: { ...current.evidence }
                } : null,
                trials: clone(history), nativeQualification: "pending-separate-manual-review"
            };
        }
        function clearHistory() {
            if (current?.state === "running") throw new RangeError("Cancel or finish the active trial before clearing its history.");
            history.length = 0;
            discardedTrials = 0;
            current = null;
        }
        return { start, observe, observeScroll, finish, interrupt, cancel, snapshot, clearHistory,
            isRunning: () => current?.state === "running" };
    }

    const api = Object.freeze({ cases, samples, contextValues, createTrials });
    if (typeof module !== "undefined" && module.exports) module.exports = api;
    else globalThis.InputLabQualification = api;
})();
