package studio

/**
 * A very small JSON reader. The bridge payloads are flat objects of scalars, so pulling in
 * kotlinx.serialization (plus its compiler plugin and GraalVM reflection config) would be more
 * machinery than the problem deserves.
 */
object Json {

    fun parse(text: String): Map<String, Any?> {
        val p = Parser(text)
        p.skipWs()
        val value = p.readValue()
        @Suppress("UNCHECKED_CAST")
        return value as? Map<String, Any?> ?: emptyMap()
    }

    fun escape(value: String): String {
        val sb = StringBuilder(value.length + 8)
        for (c in value) {
            when (c) {
                '\\' -> sb.append("\\\\")
                '"' -> sb.append("\\\"")
                '\n' -> sb.append("\\n")
                '\r' -> sb.append("\\r")
                '\t' -> sb.append("\\t")
                else -> sb.append(c)
            }
        }
        return sb.toString()
    }

    private class Parser(private val s: String) {
        private var i = 0

        fun skipWs() {
            while (i < s.length && s[i].isWhitespace()) i++
        }

        fun readValue(): Any? {
            skipWs()
            if (i >= s.length) return null
            return when (s[i]) {
                '{' -> readObject()
                '[' -> readArray()
                '"' -> readString()
                't' -> { expect("true"); true }
                'f' -> { expect("false"); false }
                'n' -> { expect("null"); null }
                else -> readNumber()
            }
        }

        private fun readObject(): Map<String, Any?> {
            val map = LinkedHashMap<String, Any?>()
            i++ // {
            skipWs()
            if (i < s.length && s[i] == '}') { i++; return map }
            while (i < s.length) {
                skipWs()
                val key = readString()
                skipWs()
                if (i < s.length && s[i] == ':') i++
                map[key] = readValue()
                skipWs()
                if (i < s.length && s[i] == ',') { i++; continue }
                if (i < s.length && s[i] == '}') { i++; break }
                break
            }
            return map
        }

        private fun readArray(): List<Any?> {
            val list = ArrayList<Any?>()
            i++ // [
            skipWs()
            if (i < s.length && s[i] == ']') { i++; return list }
            while (i < s.length) {
                list.add(readValue())
                skipWs()
                if (i < s.length && s[i] == ',') { i++; continue }
                if (i < s.length && s[i] == ']') { i++; break }
                break
            }
            return list
        }

        private fun readString(): String {
            if (i < s.length && s[i] == '"') i++
            val sb = StringBuilder()
            while (i < s.length) {
                val c = s[i++]
                when (c) {
                    '"' -> return sb.toString()
                    '\\' -> {
                        if (i >= s.length) break
                        when (val e = s[i++]) {
                            'n' -> sb.append('\n')
                            'r' -> sb.append('\r')
                            't' -> sb.append('\t')
                            'b' -> sb.append('\b')
                            'f' -> sb.append('\u000C')
                            'u' -> {
                                if (i + 4 <= s.length) {
                                    sb.append(s.substring(i, i + 4).toInt(16).toChar())
                                    i += 4
                                }
                            }
                            else -> sb.append(e)
                        }
                    }
                    else -> sb.append(c)
                }
            }
            return sb.toString()
        }

        private fun readNumber(): Any? {
            val start = i
            while (i < s.length && (s[i].isDigit() || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E')) i++
            val raw = s.substring(start, i)
            if (raw.isEmpty()) return null
            return raw.toDoubleOrNull()
        }

        private fun expect(word: String) {
            if (s.startsWith(word, i)) i += word.length
        }
    }
}

internal fun Map<String, Any?>.str(key: String, fallback: String = ""): String =
    (this[key] as? String) ?: fallback

internal fun Map<String, Any?>.num(key: String, fallback: Int = 0): Int =
    (this[key] as? Double)?.toInt() ?: fallback

internal fun Map<String, Any?>.dbl(key: String, fallback: Double = 0.0): Double =
    (this[key] as? Double) ?: fallback

internal fun Map<String, Any?>.bool(key: String, fallback: Boolean = false): Boolean =
    (this[key] as? Boolean) ?: fallback
