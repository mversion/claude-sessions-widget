#!/usr/bin/env node
// Claude Code hook: records each session's state to ~/.claude/streamdeck-sessions/<session_id>.json
// so Claude Sessions can show it. Must stay silent on stdout (UserPromptSubmit output is
// injected into the conversation) and must never fail the hook.
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const STATE_DIR = path.join(os.homedir(), ".claude", "streamdeck-sessions");

function readStdin() {
	try {
		return fs.readFileSync(0, "utf8");
	} catch {
		return "";
	}
}

function readJson(file) {
	try {
		return JSON.parse(fs.readFileSync(file, "utf8"));
	} catch {
		return null;
	}
}

function writeJsonAtomic(file, data) {
	const tmp = `${file}.${process.pid}.tmp`;
	fs.writeFileSync(tmp, JSON.stringify(data, null, 2));
	fs.renameSync(tmp, file);
}

function promptToLabel(text) {
	if (typeof text !== "string") return "";
	// Drop tags the harness wraps around prompts (system reminders, pasted content, commands).
	const clean = text
		.replace(/<([a-z_-]+)[^>]*>[\s\S]*?<\/\1>/gi, " ")
		.replace(/<[^>]+>/g, " ")
		.replace(/\s+/g, " ")
		.trim();
	return clean.slice(0, 60);
}

// First real user prompt in the transcript, for sessions that started before the hook was installed.
function labelFromTranscript(transcriptPath) {
	if (!transcriptPath) return "";
	try {
		const fd = fs.openSync(transcriptPath, "r");
		const buf = Buffer.alloc(256 * 1024);
		const n = fs.readSync(fd, buf, 0, buf.length, 0);
		fs.closeSync(fd);
		for (const line of buf.toString("utf8", 0, n).split("\n")) {
			let entry;
			try {
				entry = JSON.parse(line);
			} catch {
				continue;
			}
			if (entry?.type !== "user" || entry.isMeta) continue;
			const content = entry.message?.content;
			const text = typeof content === "string" ? content : Array.isArray(content) ? content.find((c) => c?.type === "text")?.text : "";
			const label = promptToLabel(text);
			if (label) return label;
		}
	} catch {
		// Transcript missing or unreadable.
	}
	return "";
}

function main() {
	const input = JSON.parse(readStdin() || "{}");
	const sessionId = input.session_id;
	if (!sessionId) return;

	fs.mkdirSync(STATE_DIR, { recursive: true });
	const file = path.join(STATE_DIR, `${sessionId.replace(/[^\w-]/g, "_")}.json`);
	const event = input.hook_event_name;

	if (event === "SessionEnd") {
		// Keep a copy in ended/ so the app can list recent sessions.
		const prev = readJson(file);
		if (prev) {
			const endedDir = path.join(STATE_DIR, "ended");
			fs.mkdirSync(endedDir, { recursive: true });
			const now = Date.now();
			writeJsonAtomic(path.join(endedDir, path.basename(file)), {
				...prev,
				state: "ended",
				stateSince: now,
				updated: now,
				endReason: input.reason || "",
			});
		}
		fs.rmSync(file, { force: true });
		return;
	}

	const now = Date.now();
	const prev = readJson(file);
	const session = prev ?? {
		id: sessionId,
		started: now,
		state: "idle",
		stateSince: now,
		label: "",
		labelTried: false,
	};
	session.cwd = input.cwd || session.cwd || "";
	session.project = path.basename(session.cwd) || session.project || "";
	session.transcript = input.transcript_path || session.transcript || "";
	session.updated = now;

	let state = session.state;
	let detail = "";
	switch (event) {
		case "SessionStart":
			// "compact" happens mid-turn; leave the state alone for it.
			if (input.source !== "compact") state = "idle";
			break;
		case "UserPromptSubmit":
			state = "working";
			if (!session.label) session.label = promptToLabel(input.prompt);
			break;
		case "PreToolUse":
		case "PostToolUse":
			state = "working";
			break;
		case "PermissionRequest":
			state = "attention";
			detail = input.tool_name ? `Allow ${input.tool_name}?` : "";
			break;
		case "Notification":
			// idle_prompt repeats what Stop already reported and would undo an acknowledgement.
			if (input.notification_type === "auth_success" || input.notification_type === "idle_prompt") break;
			state = "attention";
			detail = input.message || "";
			break;
		case "Stop":
			state = "waiting";
			break;
	}

	if (state !== session.state) session.stateSince = now;
	session.state = state;
	session.detail = state === "attention" ? detail || session.detail || "" : "";

	if (!session.label && !session.labelTried) {
		session.label = labelFromTranscript(session.transcript);
		session.labelTried = true;
	}

	writeJsonAtomic(file, session);
}

try {
	main();
} catch {
	// Never block Claude because the bookkeeping failed.
}
process.exit(0);
