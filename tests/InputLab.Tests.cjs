"use strict";

const { test } = require("node:test");
const assert = require("node:assert/strict");
const { createRecorder, eventTypes } = require("..\\samples\\InputLab\\input-state.js");
const { createTrials, samples } = require("..\\samples\\InputLab\\qualification-state.js");

test("reports the exact shape, counts duplicates, and bounds event history", () => {
    const recorder = createRecorder();
    for (let i = 0; i < 1000; i++) {
        recorder.record({ type: "click", isTrusted: true }, "click-target", i);
    }
    const report = recorder.snapshot();
    assert.deepEqual(Object.keys(report), [
        "schemaVersion", "eventCount", "buttonActivations", "counts",
        "activePointerIds", "recentEvents"
    ]);
    assert.equal(report.schemaVersion, 1);
    assert.equal(report.eventCount, 1000);
    assert.equal(report.buttonActivations, 1000);
    assert.equal(report.counts.click, 1000);
    assert.equal(report.recentEvents.length, 200);
    assert.equal(report.recentEvents[0].sequence, 801);
    assert.equal(report.recentEvents.at(-1).sequence, 1000);
});

test("preserves signed coordinates, fractional wheel deltas, and repeat metadata", () => {
    const recorder = createRecorder();
    recorder.record({
        type: "wheel", clientX: -125, clientY: 42.5, deltaX: -0.5,
        deltaY: 120, deltaMode: 0, ctrlKey: true
    }, "scroll-box", 1);
    recorder.record({ type: "keydown", repeat: true, key: "SECRET", code: "SECRET" }, "text-input", 2);
    const [wheel, key] = recorder.snapshot().recentEvents;
    assert.equal(wheel.clientX, -125);
    assert.equal(wheel.clientY, 42.5);
    assert.equal(wheel.deltaX, -0.5);
    assert.equal(wheel.deltaY, 120);
    assert.equal(wheel.deltaMode, 0);
    assert.equal(wheel.ctrlKey, true);
    assert.equal(key.repeat, true);
    assert.equal(key.key, undefined);
    assert.equal(key.code, undefined);
});

test("tracks multiple pointers and handles up, cancellation, capture loss, and blur", () => {
    const recorder = createRecorder();
    const send = (type, pointerId) => recorder.record({ type, pointerId, pointerType: "touch" }, "drag-pad", 0);
    send("pointerdown", 2);
    send("pointerdown", 1);
    assert.deepEqual(recorder.snapshot().activePointerIds, [1, 2]);
    send("pointerup", 1);
    assert.equal(recorder.hasPointer(1), false);
    send("pointercancel", 2);
    assert.deepEqual(recorder.snapshot().activePointerIds, []);
    send("pointerdown", 3);
    send("lostpointercapture", 3);
    assert.equal(recorder.hasPointer(3), false);
    send("pointerdown", 4);
    recorder.record({ type: "blur" }, "window", 1);
    assert.deepEqual(recorder.snapshot().activePointerIds, []);
});

test("exports only allowed metadata, never entered text or arbitrary event data", () => {
    const recorder = createRecorder();
    for (const type of ["keydown", "beforeinput", "input", "compositionupdate", "compositionend"]) {
        recorder.record({
            type, key: "PRIVATE", code: "PRIVATE", data: "PRIVATE", value: "PRIVATE",
            clipboardData: "PRIVATE", target: { value: "PRIVATE" },
            url: "https://example.invalid/?token=PRIVATE", extra: "PRIVATE"
        }, "text-input", 0);
    }
    const serialized = JSON.stringify(recorder.snapshot());
    assert.equal(serialized.includes("PRIVATE"), false);
    for (const entry of recorder.snapshot().recentEvents) {
        assert.deepEqual(Object.keys(entry), ["sequence", "type", "targetId", "elapsedMs", "isTrusted"]);
    }
});

test("returns independent report snapshots and counts only the activation target", () => {
    const recorder = createRecorder(1);
    recorder.record({ type: "click" }, "drag-pad", 0);
    const first = recorder.snapshot();
    first.counts.click = 50;
    first.recentEvents[0].type = "modified";
    first.activePointerIds.push(99);
    assert.equal(recorder.snapshot().counts.click, 1);
    assert.equal(recorder.snapshot().buttonActivations, 0);
    assert.equal(recorder.snapshot().recentEvents[0].type, "click");
    assert.deepEqual(recorder.snapshot().activePointerIds, []);
});

test("rejects invalid recorder input without partially recording it", () => {
    for (const limit of [0, -1, 0.5, 2001, NaN]) {
        assert.throws(() => createRecorder(limit), RangeError);
    }
    const recorder = createRecorder();
    assert.throws(() => recorder.record(null, "window", 0), TypeError);
    assert.throws(() => recorder.record({ type: "unknown" }, "window", 0), TypeError);
    assert.throws(() => recorder.record({ type: "click" }, "PRIVATE", 0), TypeError);
    assert.throws(() => recorder.record({ type: "click" }, "window", -1), RangeError);
    assert.throws(() => recorder.record({ type: "click" }, "window", Infinity), RangeError);
    assert.throws(() => recorder.record({ type: "pointerdown" }, "drag-pad", 0), TypeError);
    assert.equal(recorder.snapshot().eventCount, 0);
    assert.equal(Object.isFrozen(eventTypes), true);
});

function trialFixture(caseId, expectedActions = null, context = {}, historyLimit = 50) {
    const recorder = createRecorder(1);
    const trials = createTrials(historyLimit);
    let time = 0;
    trials.start({ caseId, expectedActions, context }, time);
    return {
        trials,
        send(type, targetId, values = {}, details = {}) {
            const entry = recorder.record({ type, isTrusted: false, ...values }, targetId, ++time);
            trials.observe(entry, details);
        },
        scroll(left, top) { trials.observeScroll(left, top, ++time); },
        finish(text = "", declarations = {}) { return trials.finish(++time, declarations, text); },
        time: () => ++time
    };
}

test("normalized records are independent and never return secret event fields", () => {
    const recorder = createRecorder();
    const entry = recorder.record({ type: "keydown", key: "PRIVATE", data: "PRIVATE", repeat: false }, "text-input", 0);
    entry.type = "mutated";
    assert.equal(JSON.stringify(entry).includes("PRIVATE"), false);
    assert.equal(recorder.snapshot().recentEvents[0].type, "keydown");
});

test("trial count matches remain separate from native qualification and reference size", () => {
    const testCase = trialFixture("click-count", 2, { session: "Remote", device: "Synthetic" });
    testCase.send("click", "click-target");
    testCase.send("click", "click-target");
    const report = testCase.finish("", { actionsPerformedManually: true, externalTargetsUnaffected: true });
    assert.deepEqual(Object.keys(report), [
        "schemaVersion", "experiment", "trialId", "caseId", "requirements", "state",
        "startedAtMs", "finishedAtMs", "elapsedMs", "expectedActions", "referenceActionCount",
        "referenceCountReached", "sampleId", "sampleMatches", "observed", "context",
        "eventEvidence", "operatorDeclarations", "comparison", "issues", "nativeQualification"
    ]);
    assert.equal(report.comparison, "match");
    assert.equal(report.referenceCountReached, false);
    assert.equal(report.eventEvidence.syntheticEvents, 2);
    assert.equal(report.eventEvidence.isTrustedProvesPhysicalInput, false);
    assert.equal(report.context.source, "operator-declared-not-detected");
    assert.equal(report.context.session, "Remote");
    assert.equal(report.nativeQualification, "pending-separate-manual-review");
});

test("1000 trusted browser events still do not certify physical input", () => {
    const testCase = trialFixture("click-count", 1000);
    for (let index = 0; index < 1000; index++) testCase.send("click", "click-target", { isTrusted: true });
    const report = testCase.finish();
    assert.equal(report.comparison, "match");
    assert.equal(report.referenceCountReached, true);
    assert.equal(report.eventEvidence.trustedEvents, 1000);
    assert.equal(report.nativeQualification, "pending-separate-manual-review");
    assert.equal(report.operatorDeclarations.actionsPerformedManually, false);
});

test("trial counts expose missing and duplicate activations", () => {
    const missing = trialFixture("click-count", 2);
    missing.send("click", "click-target");
    assert.equal(missing.finish().comparison, "incomplete");
    const duplicate = trialFixture("click-count", 1);
    duplicate.send("click", "click-target");
    duplicate.send("click", "click-target");
    assert.equal(duplicate.finish().comparison, "mismatch");
    const none = trialFixture("click-count", 1000);
    assert.equal(none.finish().referenceCountReached, false);
});

test("key trials require balanced unmodified A sequences without repeats", () => {
    const testCase = trialFixture("key-count", 2);
    for (let index = 0; index < 2; index++) {
        testCase.send("keydown", "text-input", { key: "PRIVATE", repeat: false }, { matchesKeySample: true });
        testCase.send("keyup", "text-input", { key: "PRIVATE" }, { matchesKeySample: true });
    }
    const report = testCase.finish();
    assert.equal(report.comparison, "match");
    assert.equal(report.observed.keyDowns, 2);
    assert.equal(report.observed.keyUps, 2);
    assert.equal(report.observed.heldKeys, 0);
    assert.equal(JSON.stringify(report).includes("PRIVATE"), false);
});

test("key trials report repeats, modifiers, wrong samples and held keys", () => {
    const testCase = trialFixture("key-count", 1);
    testCase.send("keydown", "text-input", { repeat: false, ctrlKey: true }, { matchesKeySample: false });
    testCase.send("keydown", "text-input", { repeat: true }, { matchesKeySample: true });
    const report = testCase.finish();
    assert.equal(report.comparison, "mismatch");
    assert.equal(report.observed.repeatDowns, 1);
    assert.equal(report.observed.heldKeys, 1);
    assert.ok(report.issues.includes("UnexpectedKeySequence"));
    const unknown = trialFixture("key-count", 1);
    unknown.send("keydown", "text-input");
    unknown.send("keyup", "text-input");
    assert.ok(unknown.finish().issues.includes("KeySampleNotObserved"));
});

test("balanced totals cannot hide an overlapping non-repeat A press", () => {
    const trial = trialFixture("key-count", 2);
    for (const type of ["keydown", "keydown", "keyup", "keyup"]) {
        trial.send(type, "text-input", { repeat: false }, { matchesKeySample: true });
    }
    const report = trial.finish();
    assert.equal(report.comparison, "mismatch");
    assert.ok(report.issues.includes("UnexpectedKeySequence"));
});

test("drag trials balance releases/cancellations without double-counting capture loss", () => {
    const testCase = trialFixture("drag-release", 2);
    testCase.send("pointerdown", "drag-pad", { pointerId: 1, pointerType: "mouse" });
    testCase.send("pointermove", "drag-pad", { pointerId: 1 }, { outsidePad: true });
    testCase.send("pointerup", "drag-pad", { pointerId: 1 });
    testCase.send("lostpointercapture", "drag-pad", { pointerId: 1 });
    testCase.send("pointerdown", "drag-pad", { pointerId: 2, pointerType: "touch" });
    testCase.send("pointermove", "drag-pad", { pointerId: 2 }, { outsidePad: true });
    testCase.send("pointercancel", "drag-pad", { pointerId: 2 });
    testCase.send("pointerup", "drag-pad", { pointerId: 2 });
    const report = testCase.finish();
    assert.equal(report.comparison, "match");
    assert.equal(report.observed.pointerReleases, 1);
    assert.equal(report.observed.pointerCancellations, 1);
    assert.equal(report.observed.gesturesOutsidePad, 2);
    assert.equal(report.observed.pointerTypes.mouse, 1);
    assert.equal(report.observed.pointerTypes.touch, 1);
    assert.equal(report.observed.activePointers, 0);
});

test("drag trials expose unfinished, duplicate and non-drag sequences", () => {
    const held = trialFixture("drag-release", 1);
    held.send("pointerdown", "drag-pad", { pointerId: 1 });
    held.send("pointerdown", "drag-pad", { pointerId: 1 });
    const heldReport = held.finish();
    assert.equal(heldReport.comparison, "mismatch");
    assert.ok(heldReport.issues.includes("UnreleasedPointers"));
    const click = trialFixture("drag-release", 1);
    click.send("pointerdown", "drag-pad", { pointerId: 1 });
    click.send("pointerup", "drag-pad", { pointerId: 1 });
    assert.ok(click.finish().issues.includes("GestureMoveCount"));
});

test("wheel events alone cannot satisfy actual-scroll observation", () => {
    const incomplete = trialFixture("wheel-directions");
    incomplete.send("wheel", "scroll-box", { deltaX: 0.5, deltaY: 0.5, deltaMode: 0 });
    incomplete.send("wheel", "scroll-box", { deltaX: -0.5, deltaY: -0.5, deltaMode: 0 });
    assert.ok(incomplete.finish().issues.includes("ScrollDirectionsMissing"));
    const testCase = trialFixture("wheel-directions");
    testCase.send("wheel", "scroll-box", { deltaX: 0.5, deltaY: 0.5, deltaMode: 0 });
    testCase.scroll(12, 12);
    testCase.send("wheel", "scroll-box", { deltaX: -0.5, deltaY: -0.5, deltaMode: 0 });
    testCase.scroll(0, 0);
    assert.equal(testCase.finish().comparison, "match");
});

test("IME commit compares a public sample locally without exporting entered text", () => {
    const testCase = trialFixture("ime-commit");
    testCase.send("compositionstart", "text-input", { data: "PRIVATE" });
    testCase.send("compositionupdate", "text-input", { data: "PRIVATE" });
    testCase.send("compositionend", "text-input", { data: "PRIVATE" }, { compositionEndNonempty: true });
    const report = testCase.finish(samples.ime);
    assert.equal(report.comparison, "match");
    assert.equal(report.sampleId, "cjk-basic-v1");
    assert.equal(report.sampleMatches, true);
    assert.equal(report.referenceActionCount, null);
    assert.equal(JSON.stringify(report).includes("PRIVATE"), false);
    assert.equal(JSON.stringify(report).includes(samples.ime), false);
    const mismatch = trialFixture("ime-commit");
    mismatch.send("compositionstart", "text-input");
    mismatch.send("compositionend", "text-input", {}, { compositionEndNonempty: true });
    const failed = mismatch.finish("SENSITIVE_OTHER_TEXT");
    assert.equal(failed.comparison, "mismatch");
    assert.equal(JSON.stringify(failed).includes("SENSITIVE_OTHER_TEXT"), false);
});

test("IME cancel cannot be satisfied by committing and then deleting text", () => {
    const cancel = trialFixture("ime-cancel");
    cancel.send("compositionstart", "text-input");
    cancel.send("compositionend", "text-input", {}, { compositionEndNonempty: false });
    assert.equal(cancel.finish("").comparison, "match");
    const commit = trialFixture("ime-cancel");
    commit.send("compositionstart", "text-input");
    commit.send("compositionend", "text-input", {}, { compositionEndNonempty: true });
    assert.ok(commit.finish("").issues.includes("UnexpectedCommit"));
});

test("IME cancel counts one sequence; a commit may use multiple segments", () => {
    for (const committing of [false, true]) {
        const trial = trialFixture(committing ? "ime-commit" : "ime-cancel");
        for (let segment = 0; segment < 2; segment++) {
            trial.send("compositionstart", "text-input");
            trial.send("compositionend", "text-input", {}, { compositionEndNonempty: committing });
        }
        const report = trial.finish(committing ? samples.ime : "");
        assert.equal(report.comparison, committing ? "match" : "mismatch");
        if (!committing) assert.ok(report.issues.includes("UnexpectedCompositionSequence"));
    }
});

test("blur, hidden-page interruption and cancellation never become a matching trial", () => {
    const blur = trialFixture("click-count", 1);
    blur.send("click", "click-target");
    blur.send("blur", "window");
    assert.equal(blur.trials.isRunning(), false);
    assert.equal(blur.trials.snapshot().trials[0].comparison, "interrupted");
    assert.deepEqual(blur.trials.snapshot().trials[0].issues, ["WindowBlur"]);
    assert.throws(() => blur.finish(), RangeError);
    const hidden = trialFixture("ime-commit");
    hidden.trials.interrupt("PageHidden", hidden.time());
    assert.equal(hidden.trials.snapshot().trials[0].state, "interrupted");
    const cancelled = trialFixture("click-count", 1);
    assert.equal(cancelled.trials.cancel(cancelled.time()).comparison, "cancelled");
});

test("trial history is bounded, defensive and strips unknown context/declaration fields", () => {
    const trials = createTrials(2);
    for (let index = 0; index < 3; index++) {
        trials.start({ caseId: "click-count", expectedActions: 1, context: { session: "Remote", secret: "PRIVATE" } }, index * 10);
        trials.finish(index * 10 + 1, { secret: "PRIVATE" }, "PRIVATE");
    }
    const result = trials.snapshot();
    assert.equal(result.trials.length, 2);
    assert.equal(result.discardedTrials, 1);
    assert.deepEqual(result.trials.map(item => item.trialId), [2, 3]);
    assert.equal(JSON.stringify(result).includes("PRIVATE"), false);
    result.trials[0].context.session = "mutated";
    assert.equal(trials.snapshot().trials[0].context.session, "Remote");
    trials.clearHistory();
    assert.equal(trials.snapshot().trials.length, 0);
});

test("invalid trial configuration and time fail explicitly", () => {
    for (const limit of [0, -1, 1.5, 101, NaN]) assert.throws(() => createTrials(limit), RangeError);
    const trials = createTrials();
    assert.throws(() => trials.start({ caseId: "unknown" }, 0), TypeError);
    assert.throws(() => trials.start({ caseId: "click-count", expectedActions: 0 }, 0), RangeError);
    assert.throws(() => trials.start({ caseId: "wheel-directions", expectedActions: 10 }, 0), TypeError);
    assert.throws(() => trials.start({ caseId: "click-count", expectedActions: 1, context: { session: "PRIVATE" } }, 0), TypeError);
    trials.start({ caseId: "click-count", expectedActions: 1 }, 10);
    assert.throws(() => trials.start({ caseId: "click-count", expectedActions: 1 }, 11), RangeError);
    assert.throws(() => trials.finish(9), RangeError);
    assert.throws(() => trials.clearHistory(), RangeError);
    assert.throws(() => trials.interrupt("PRIVATE", 11), TypeError);
});
