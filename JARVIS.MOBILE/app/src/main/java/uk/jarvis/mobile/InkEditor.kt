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
    val readOnly: Boolean
    val openNotice: String?

    init {
        var rejected = 0
        for (op in loaded.ops) { try { document.apply(op) } catch (_: IllegalArgumentException) { rejected++ } }
        operations = loaded.ops.size
        readOnly = loaded.recovery is InkLog.Recovery.Damaged || rejected > 0
        openNotice = when {
            loaded.recovery is InkLog.Recovery.Damaged || rejected > 0 ->
                "Part of this notebook couldn't be read, so it's read-only. Start a new notebook to keep drawing; the damaged one is kept aside."
            else -> InkViewPolicy.notice(loaded.recovery)
        }
    }

    sealed interface Command {
        data class Add(val stroke: InkStroke) : Command
        data object Undo : Command
        data object Clear : Command
        data class Apply(val ops: List<InkOp>) : Command
    }

    /** Runs one command against the latest document. Returns a notice when it was refused or not saved; null when saved. */
    fun execute(command: Command): String? {
        if (readOnly) return "This notebook is read-only because part of it couldn't be read."
        val ops = when (command) {
            is Command.Add -> listOf(InkOp.Add(command.stroke))
            Command.Undo -> listOfNotNull(document.undo())
            Command.Clear -> document.clear()
            is Command.Apply -> command.ops
        }
        for (op in ops) {
            // apply validates before changing anything, so a refused operation leaves the document as it was.
            try { document.apply(op) } catch (error: IllegalArgumentException) { return error.message }
            try { log.append(op); operations++ } catch (error: Exception) {
                // The save failed: show only what is actually on storage.
                val stored = log.load()
                document = InkDocument().also { d -> stored.ops.forEach { runCatching { d.apply(it) } } }; operations = stored.ops.size
                return "That change couldn't be saved on this phone."
            }
        }
        return null
    }
}
