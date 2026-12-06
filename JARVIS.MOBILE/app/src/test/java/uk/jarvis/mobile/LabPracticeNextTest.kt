package uk.jarvis.mobile

import com.google.gson.Gson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * ADR 0060 slice 2: the phone reads the optional practice links, bounds them, and shows "Practise next" only after the last
 * scene. Older Core responses and older saved copies have no field and still work.
 */
class LabPracticeNextTest {
    private val scenes = listOf(
        LabExplanationScene("Start", "A shop line.", "A shop line.", listOf("A", "B", "C"), 0, 1, 5, true, "What next?"),
        LabExplanationScene("Limits", "Where it stops.", "Where it stops.", listOf("A", "B", "C"), 1, 2, 5, false),
    )
    private fun link(n: Int, title: String = "Question $n") =
        LabExplanationPractice("735a3100-44bf-4f9b-8db5-${n.toString().padStart(12, '0')}", 1, title, "DistributedSystems")
    private fun lesson(practice: List<LabExplanationPractice>?) =
        LabExplanation("message-queue", 2, "How a message queue works", "messaging.queue", "Where it stops.", scenes, practice = practice)

    @Test
    fun anOlderResponseWithoutTheFieldStillParsesAndShowsNothing() {
        val json = Gson().toJson(lesson(null))   // Gson omits a null field, as an older Core or saved copy would
        assertTrue(!json.contains("practice"))
        val parsed = Gson().fromJson(json, LabExplanation::class.java)
        assertNull(parsed.practice)
        parsed.validate()
        assertEquals(emptyList<String>(), LabPracticeNext.items(parsed, finished = true))
    }

    @Test
    fun theLinksParseAndShowOnlyOnceTheLessonIsFinished() {
        val json = """{"id":"cache","version":2,"title":"Why a cache makes some reads faster","concept":"storage.cache",
            "analogyLimit":"Where it stops.","scenes":${Gson().toJson(scenes)},"kind":"authored-public",
            "practice":[{"questionId":"735a3100-44bf-4f9b-8db5-000000000030","questionVersion":1,"title":"A cache that doesn't lie","domain":"SystemDesign"}]}"""
        val parsed = Gson().fromJson(json, LabExplanation::class.java)
        parsed.validate()
        assertEquals(emptyList<String>(), LabPracticeNext.items(parsed, finished = false))
        assertEquals(listOf("A cache that doesn't lie · System design"), LabPracticeNext.items(parsed, finished = true))
    }

    @Test
    fun linksAreBounded() {
        lesson(listOf(link(3), link(45), link(8))).validate()
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(1), link(2), link(3), link(4))).validate() }
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(3), link(3))).validate() }
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(3).copy(questionId = "not-an-id"))).validate() }
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(3).copy(questionVersion = 0))).validate() }
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(3, title = ""))).validate() }
        assertThrows(IllegalArgumentException::class.java) { lesson(listOf(link(3).copy(domain = "<b>x</b>"))).validate() }
    }

    @Test
    fun domainsReadNaturally() {
        assertEquals("Distributed systems", LabPracticeNext.domainLabel("DistributedSystems"))
        assertEquals("System design", LabPracticeNext.domainLabel("SystemDesign"))
        assertEquals("API security", LabPracticeNext.domainLabel("ApiSecurity"))
        assertEquals("C# and .NET", LabPracticeNext.domainLabel("CSharpDotNet"))
    }
}
