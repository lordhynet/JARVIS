package uk.jarvis.mobile

/**
 * One open local notebook: its document, its log and whether it may be edited. Callers serialise access (the Lab writer).
 *
 * INK3: a notebook whose log stops at a complete frame that won't open, or whose operations don't replay cleanly, is
 * read-only. New strokes would be written after the unreadable point and could never be read back, so nothing is acknowledged
 * until the owner chooses an explicit recovery (start a new notebook, keeping the damaged file aside).
 * INK4: Undo and Clear are commands evaluated here, against the latest document, in the same order as every save.
 */
class InkEditor(val log: InkLog, loaded: InkLog.Loaded) {
    var document = InkDocument(); private set
    var operations = 0; private set
    var readOnly = false; private set
    var openNotice: String? = null; private set

    init { adopt(loaded) }

    /**
     * Rebuilds the editor from what is actually stored, re-evaluating replay validity every time (on open and after a failed
     * save). Damage or an operation that doesn't replay makes the notebook read-only; it never becomes writable again here.
     */
    private fun adopt(loaded: InkLog.Loaded) {
        val rebuilt = InkDocument()
        var rejected = 0
        for (op in loaded.ops) { try { rebuilt.apply(op) } catch (_: IllegalArgumentException) { rejected++ } }
        document = rebuilt; operations = loaded.ops.size
        if (loaded.recovery is InkLog.Recovery.Damaged || rejected > 0) { readOnly = true; openNotice = DAMAGED }
        else if (!readOnly) openNotice = InkViewPolicy.notice(loaded.recovery)
    }

    sealed interface Command {
        data class Add(val stroke: InkStroke) : Command
        data object Undo : Command
        data object Clear : Command
        data class Erase(val ids: Set<String>) : Command
        data class Apply(val ops: List<InkOp>) : Command
    }

    /** Runs one command against the latest document. Returns a notice when it was refused or not saved; null when saved. */
    fun execute(command: Command): String? {
        if (readOnly) return "This notebook is read-only because part of it couldn't be read."
        val ops = when (command) {
            is Command.Add -> listOf(InkOp.Add(command.stroke))
            Command.Undo -> listOfNotNull(document.undo())
            Command.Clear -> document.clear()
            is Command.Erase -> document.erase(command.ids)
            is Command.Apply -> command.ops
        }
        for (op in ops) {
            // apply validates before changing anything, so a refused operation leaves the document as it was.
            try { document.apply(op) } catch (error: IllegalArgumentException) { return error.message }
            try { log.append(op); operations++ } catch (error: Exception) {
                // The save failed: show only what is actually on storage, and stop if storage turns out to be damaged (INK3).
                val stored = try { log.load() } catch (reload: Exception) { null }
                if (stored == null) {
                    // INK3-LOAD: storage can't even be read back. Take back exactly the unsaved operation, stop editing and say so.
                    document.revert(op); readOnly = true; openNotice = UNREADABLE
                    return UNREADABLE
                }
                adopt(stored)
                return if (readOnly) DAMAGED else "That change couldn't be saved on this phone."
            }
        }
        return null
    }

    companion object {
        const val DAMAGED = "Part of this notebook couldn't be read, so it's read-only. Start a new notebook to keep drawing; the damaged one is kept aside."
        const val UNREADABLE = "This notebook couldn't be read back from this phone's storage, so it's read-only for now. Close and reopen the Lab to try again."
    }
}
