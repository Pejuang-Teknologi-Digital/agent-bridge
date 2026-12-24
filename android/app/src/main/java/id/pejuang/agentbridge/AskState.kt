package id.pejuang.agentbridge

// Picks and "Other" text for agent questions, shared by the island card and the full page.
// Keyed by question text, so a prompt that comes back under a new id keeps its picks.
object AskState {
    private val picks = HashMap<String, MutableSet<Int>>()
    private val others = HashMap<String, String>()

    // Question the full page has open; the island card stays out of its way
    @Volatile var shownId = -1
    @Volatile var shownKey = ""

    fun keyOf(a: AgentAsk) = if (a.question) a.questions.joinToString("\u0001") { it.question } else if (a.isPlan) "plan:" + a.plan.hashCode() else ""

    fun showing(a: AgentAsk) = a.id == shownId || (shownKey.isNotEmpty() && keyOf(a) == shownKey)

    fun picked(q: AskQuestion): MutableSet<Int> = picks.getOrPut(q.question) { mutableSetOf() }
    fun other(q: AskQuestion) = others[q.question].orEmpty()
    fun setOther(q: AskQuestion, s: String) { others[q.question] = s }

    fun toggle(q: AskQuestion, oi: Int) {
        val chosen = picked(q)
        if (q.multi) { if (!chosen.remove(oi)) chosen.add(oi) }
        else {
            chosen.clear()
            chosen.add(oi)
            // Picking an option drops the free text
            others.remove(q.question)
        }
    }

    // Answer for one question, null while unanswered; same rule as the laptop
    fun value(q: AskQuestion): String? {
        val other = other(q).replace('\n', ' ').trim()
        val chosen = picks[q.question].orEmpty()
        if (!q.multi) return other.ifEmpty { chosen.firstOrNull()?.let { q.options.getOrNull(it)?.label } }
        val parts = q.options.indices.filter { it in chosen }.map { q.options[it].label } + listOfNotNull(other.ifEmpty { null })
        return if (parts.isEmpty()) null else parts.joinToString(", ")
    }

    fun ready(a: AgentAsk) = a.questions.isNotEmpty() && a.questions.all { value(it) != null }

    fun answers(a: AgentAsk): Map<String, String>? {
        val map = a.questions.mapNotNull { q -> value(q)?.let { q.question to it } }.toMap()
        return if (map.size == a.questions.size) map else null
    }

    fun forget(a: AgentAsk) = a.questions.forEach { picks.remove(it.question); others.remove(it.question) }
}
