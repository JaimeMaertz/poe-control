package switchcli

import (
	"regexp"
	"strings"
)

// A configuration line normally answers nothing. What a switch does print is judged three ways: a refusal
// (Family.Error), a line known to be harmless (Family.Known, the command echoed again), or
// something this package hasn't seen. The last stops the run too, because it may be a refusal in new words,
// as an M4300's "Value is out of range" was.

// ciscoConsole is a console message of severity warning to debug, which can land in any command's output:
// "01-Jan-2026 12:00:00 %LINK-W-Down:  gi1/0/5", "%COPY-N-TRAP: The copy operation was completed successfully".
const ciscoConsole = `(?:\d{2}-[A-Za-z]{3}-\d{4} \d{2}:\d{2}:\d{2} :?)?%[A-Z0-9_]+-[WNID]-`

var (
	ciscoKnown = regexp.MustCompile(`^(?:` + ciscoConsole + `|Copy succeeded\b)`)
	// Each seen on a real switch: key generation, a gateway set before its interface is up, and a save.
	netgearKnown = regexp.MustCompile(`^(?:` +
		`(?:RSA|DSA) key generation (?:started|complete)` +
		`|\.*\s*(?:key generation )?complete\.?$` +
		`|Notice! The configured default gateway will not take effect until ` +
		`|Config file 'startup-config' created successfully` +
		`|Configuration Saved!` +
		`)`)
)

// isShow says whether command only prints ("show …", "do show …"): its output is an answer, not a reply to judge.
func isShow(command string) bool {
	f := strings.Fields(strings.ToLower(command))
	if len(f) > 0 && f[0] == "do" {
		f = f[1:]
	}
	return len(f) > 0 && len(f[0]) >= 2 && strings.HasPrefix("show", f[0])
}

// unknownLines are the lines of reply that are neither harmless nor blank. answered is what was typed to a
// question in this command ("" for none), which the switch echoes.
func (s *Switch) unknownLines(command, reply, answered string) []string {
	command = strings.TrimSpace(command)
	var unknown []string
	for _, line := range strings.Split(reply, "\n") {
		l := strings.TrimSpace(line)
		switch {
		case l == "" || (answered != "" && l == answered):
		case s.Family.Known != nil && s.Family.Known.MatchString(l):
		case s.Family.Prompt.MatchString("\n" + l):
		case isEcho(command, l):
		default:
			unknown = append(unknown, l)
		}
	}
	return unknown
}

// isEcho says whether line is the command typed back: again after a console message, cut short by one
// ("n" of "no eee enable"), after its prompt, or scrolled sideways ("SW(config)#$ping vlan 1 static …").
func isEcho(command, line string) bool {
	if strings.HasPrefix(command, line) {
		return true
	}
	i := strings.LastIndex(line, "#")
	if i < 0 {
		return false
	}
	rest := strings.TrimSpace(line[i+1:])
	if cut, scrolled := strings.CutPrefix(rest, "$"); scrolled {
		return cut != "" && strings.HasSuffix(command, cut)
	}
	return rest != "" && strings.HasPrefix(command, rest)
}
