"use strict";

(function () {
    let recorder = InputLabState.createRecorder();
    let startedAt = performance.now();
    let renderPending = false;
    const pad = document.getElementById("drag-pad");
    const status = document.getElementById("status");
    const recent = document.getElementById("recent");
    const report = document.getElementById("report");
    const scrollBox = document.getElementById("scroll-box");
    const textInput = document.getElementById("text-input");
    const trials = InputLabQualification.createTrials();
    const trialCase = document.getElementById("trial-case");
    const expected = document.getElementById("trial-expected");
    const trialStatus = document.getElementById("trial-status");
    const trialError = document.getElementById("trial-error");
    const trialStart = document.getElementById("trial-start");
    const trialFinish = document.getElementById("trial-finish");
    const trialCancel = document.getElementById("trial-cancel");
    const trialManual = document.getElementById("trial-manual");
    const trialIsolation = document.getElementById("trial-isolation");
    const contextFields = {};
    const now = () => performance.now() - startedAt;

    for (const trial of InputLabQualification.cases) {
        trialCase.add(new Option(trial.label, trial.id));
    }
    trialCase.selectedIndex = 0;
    for (const [name, values] of Object.entries(InputLabQualification.contextValues)) {
        const label = document.createElement("label");
        label.textContent = name.replace(/[A-Z]/g, letter => " " + letter.toLowerCase());
        const select = document.createElement("select");
        select.size = 2;
        select.id = "trial-context-" + name;
        label.htmlFor = select.id;
        for (const value of values) select.add(new Option(value, value));
        select.selectedIndex = 0;
        label.append(select);
        document.getElementById("trial-context").append(label);
        contextFields[name] = select;
    }
    document.getElementById("ime-sample").textContent = InputLabQualification.samples.ime;

    function trialSummary(trial) {
        if (!trial) return "No trial started.";
        const data = trial.observed;
        const count = trial.caseId === "click-count" ? data.activations
            : trial.caseId === "key-count" ? data.keyUps : data.pointerReleases + data.pointerCancellations;
        const progress = trial.expectedActions ? ` · ${count}/${trial.expectedActions}` : "";
        const issue = trial.issues?.length ? ` · ${trial.issues[0]}` : "";
        return `Trial ${trial.trialId} · ${trial.caseId}${progress} · ${trial.comparison ?? trial.state}${issue}`;
    }

    function showTrialState() {
        const selected = InputLabQualification.cases.find(item => item.id === trialCase.value);
        const snapshot = trials.snapshot();
        const current = snapshot.current ?? snapshot.trials.at(-1);
        trialStatus.textContent = current ? JSON.stringify(current, null, 2) : "No trial started.";
        const announcement = trialSummary(current);
        const liveStatus = document.getElementById("trial-announcement");
        if (liveStatus.textContent !== announcement) {
            liveStatus.textContent = announcement;
            if (current && current.state !== "running" && current.comparison !== "match") liveStatus.dataset.tone = "warn";
            else delete liveStatus.dataset.tone;
        }
        document.getElementById("trial-instructions").textContent = selected.instructions;
        const running = trials.isRunning();
        trialCase.disabled = running;
        expected.disabled = running || !selected.counted;
        for (const select of Object.values(contextFields)) select.disabled = running;
        trialStart.disabled = running;
        trialFinish.disabled = !running;
        trialCancel.disabled = !running;
        trialManual.disabled = trialIsolation.disabled = !running;
        document.getElementById("trial-clear").disabled = running;
    }

    function trialAction(action) {
        trialError.textContent = "";
        try { action(); }
        catch (error) {
            if (!(error instanceof TypeError || error instanceof RangeError)) throw error;
            trialError.textContent = error.message;
        }
        showTrialState();
    }

    function render() {
        renderPending = false;
        const data = recorder.snapshot();
        status.textContent = `Button activations: ${data.buttonActivations}\n` +
            `Observed events: ${data.eventCount}\n` +
            `Active pointer IDs: ${data.activePointerIds.join(", ") || "none"}\n` +
            JSON.stringify(data.counts, null, 2);
        recent.textContent = JSON.stringify(data.recentEvents.slice(-10), null, 2);
        showTrialState();
    }

    function observe(event, targetId) {
        const entry = recorder.record(event, targetId, now());
        if (trials.isRunning()) {
            const bounds = pad.getBoundingClientRect();
            try {
                trials.observe(entry, {
                    outsidePad: typeof event.clientX === "number" && typeof event.clientY === "number"
                        ? event.clientX < bounds.left || event.clientX >= bounds.right ||
                          event.clientY < bounds.top || event.clientY >= bounds.bottom : undefined,
                    matchesKeySample: typeof event.key === "string"
                        ? event.key.toLowerCase() === InputLabQualification.samples.key : undefined,
                    compositionEndNonempty: typeof event.data === "string" ? event.data.length > 0 : undefined
                });
            } catch (error) {
                if (!(error instanceof TypeError || error instanceof RangeError)) throw error;
                trialError.textContent = error.message;
                trials.interrupt("InvalidObservation", now());
            }
        }
        if (!renderPending) {
            renderPending = true;
            requestAnimationFrame(render);
        }
    }

    for (const type of InputLabState.eventTypes) {
        if (type === "focus" || type === "blur") {
            window.addEventListener(type, event => observe(event, "window"));
            continue;
        }
        document.addEventListener(type, event => {
            const target = event.target instanceof Element
                ? event.target.closest("[data-lab-target]") : null;
            if (target) {
                observe(event, target.dataset.labTarget);
            } else if (recorder.hasPointer(event.pointerId)) {
                observe(event, "window");
            }
        }, { capture: true, passive: true });
    }

    pad.addEventListener("pointerdown", event => pad.setPointerCapture(event.pointerId));
    scrollBox.addEventListener("scroll", () => {
        if (trials.isRunning()) {
            trials.observeScroll(scrollBox.scrollLeft, scrollBox.scrollTop, now());
            showTrialState();
        }
    }, { passive: true });
    document.addEventListener("visibilitychange", () => {
        if (document.hidden && trials.isRunning()) {
            trials.interrupt("PageHidden", now());
            showTrialState();
        }
    });

    function selectTarget() {
        const target = trialCase.value === "click-count" ? document.getElementById("click-target")
            : trialCase.value === "drag-release" ? pad : trialCase.value === "wheel-directions" ? scrollBox : textInput;
        document.querySelector(".targets .current")?.classList.remove("current");
        target.closest("section").classList.add("current");
        document.getElementById("ime-hint").hidden = !trialCase.value.startsWith("ime-");
        showTrialState();
    }
    trialCase.addEventListener("change", selectTarget);
    // Transfer focus after Enter is released, so its keyup never counts as a test keystroke.
    let enterArmed = false;
    trialStart.addEventListener("keydown", event => {
        if (event.key !== "Enter") return;
        event.preventDefault();
        if (!event.repeat) enterArmed = true;
    });
    trialStart.addEventListener("blur", () => { enterArmed = false; });
    trialStart.addEventListener("keyup", event => {
        if (event.key !== "Enter" || !enterArmed) return;
        enterArmed = false;
        trialStart.click();
    });
    trialStart.addEventListener("click", () => trialAction(() => {
        if (recorder.snapshot().activePointerIds.length !== 0) {
            throw new RangeError("Release existing pointer contacts before starting a trial.");
        }
        const selected = InputLabQualification.cases.find(item => item.id === trialCase.value);
        const context = Object.fromEntries(Object.entries(contextFields).map(([key, select]) => [key, select.value]));
        trials.start({ caseId: selected.id, expectedActions: selected.counted ? Number(expected.value) : null, context },
            now(), { left: 0, top: 0 });
        report.value = "";
        textInput.value = "";
        scrollBox.scrollTo(0, 0);
        trialManual.checked = false;
        trialIsolation.checked = false;
        if (selected.id === "key-count" || selected.id.startsWith("ime-")) textInput.focus();
    }));
    trialFinish.addEventListener("click", () => trialAction(() => {
        trials.finish(now(), {
            actionsPerformedManually: trialManual.checked,
            externalTargetsUnaffected: trialIsolation.checked
        }, textInput.value);
    }));
    trialCancel.addEventListener("click", () => trialAction(() => trials.cancel(now())));
    document.getElementById("trial-clear").addEventListener("click", () => trialAction(() => {
        trials.clearHistory();
        report.value = "";
        trialManual.checked = trialIsolation.checked = false;
    }));

    document.getElementById("reset").addEventListener("click", () => {
        if (trials.isRunning()) trials.cancel(now());
        for (const id of recorder.snapshot().activePointerIds) {
            if (pad.hasPointerCapture(id)) {
                pad.releasePointerCapture(id);
            }
        }
        recorder = InputLabState.createRecorder();
        startedAt = performance.now();
        textInput.value = "";
        scrollBox.scrollTo(0, 0);
        report.value = "";
        trialManual.checked = trialIsolation.checked = false;
        trialError.textContent = "";
        render();
    });

    document.getElementById("export").addEventListener("click", () => {
        report.value = JSON.stringify({
            ...recorder.snapshot(),
            qualification: trials.snapshot(),
            viewport: {
                width: window.innerWidth,
                height: window.innerHeight,
                devicePixelRatio: window.devicePixelRatio
            }
        }, null, 2);
    });

    selectTarget();
    render();
})();
