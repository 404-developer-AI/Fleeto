package connect

import (
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"unicode"

	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
)

// pinned is what Fleeto Connect remembers of an instance once the technician agreed to its first session (0.9.1).
type pinned struct {
	InstanceID string `json:"instanceId"`
	// SigningKey is the base64 of the raw ed25519 public key of the instance; every later session must be signed with it.
	SigningKey string `json:"signingKey"`
	// UserID is the user whose links open without a question; UserName is for messages.
	UserID   string `json:"userId"`
	UserName string `json:"userName"`
}

// instances is instances.json: the hosts the technician allowed, and what is pinned of each. An instance allowed before 0.9.1 has nothing
// pinned yet, so its next session is asked about once.
type instances struct {
	Allowed []string          `json:"allowed"`
	Pinned  map[string]pinned `json:"pinned,omitempty"`
}

func (a *App) instancesFile() string { return filepath.Join(a.ConfigDir, "instances.json") }

func (a *App) readInstances() (instances, error) {
	var list instances
	data, err := os.ReadFile(a.instancesFile())
	if errors.Is(err, os.ErrNotExist) {
		return list, nil
	}
	if err != nil {
		return list, fmt.Errorf("Fleeto Connect cannot read its settings: %w", err)
	}
	if json.Unmarshal(data, &list) != nil {
		// Damaged settings allow nothing: every instance is asked about again.
		return instances{}, nil
	}
	return list, nil
}

func (a *App) changeInstances(change func(*instances)) error {
	list, err := a.readInstances()
	if err != nil {
		return err
	}
	if list.Pinned == nil {
		list.Pinned = map[string]pinned{}
	}
	change(&list)
	if err := os.MkdirAll(a.ConfigDir, 0o700); err != nil {
		return err
	}
	data, _ := json.MarshalIndent(list, "", "  ")
	temp := a.instancesFile() + ".tmp"
	if err := os.WriteFile(temp, data, 0o600); err != nil {
		return err
	}
	return os.Rename(temp, a.instancesFile())
}

func (a *App) allow(instance string) error {
	return a.changeInstances(func(list *instances) {
		if !slices.Contains(list.Allowed, instance) {
			list.Allowed = append(list.Allowed, instance)
		}
	})
}

func (a *App) pin(instance string, p pinned) error {
	return a.changeInstances(func(list *instances) { list.Pinned[instance] = p })
}

// Forget removes an instance and the signing key pinned for it, so its next link is asked about as the first time. It is the deliberate step
// after an instance got another signing key.
func (a *App) Forget(instance string) error {
	instance = strings.ToLower(instance)
	if !ValidInstance(instance) {
		return errors.New("this is not the address of a Fleeto instance")
	}
	return a.changeInstances(func(list *instances) {
		list.Allowed = slices.DeleteFunc(list.Allowed, func(known string) bool { return known == instance })
		delete(list.Pinned, instance)
	})
}

// verify checks the token of a ticket with the signing key pinned for the instance, or with the one the instance sent when nothing is pinned
// yet. Everything Fleeto Connect uses about the endpoint and the user comes from the token it returns.
func verify(link Link, ticket *Ticket, public []byte, known pinned) (*remote.ConnectToken, error) {
	key, err := base64.StdEncoding.DecodeString(ticket.SigningKey)
	if err != nil || len(key) != ed25519.PublicKeySize {
		return nil, fmt.Errorf("%s did not send its signing key, so this Fleeto Connect cannot check the session. Ask your admin to update Fleeto on %s",
			link.Instance, link.Instance)
	}
	if known.SigningKey != "" && known.SigningKey != ticket.SigningKey {
		return nil, changedKey(link, "with another signing key ("+signingKeyID(key)+") than the one Fleeto Connect remembered")
	}
	payload, payloadErr := base64.StdEncoding.DecodeString(ticket.Token)
	signature, signatureErr := base64.StdEncoding.DecodeString(ticket.Signature)
	if payloadErr != nil || signatureErr != nil {
		return nil, errors.New("the session token cannot be read")
	}
	token, err := remote.VerifyConnectToken(payload, signature, key, link.ClaimID, public)
	if err != nil {
		return nil, fmt.Errorf("the answer of %s was refused: %w. Open the web interface from Fleeto again, and tell your admin if it happens again",
			link.Instance, err)
	}
	if known.InstanceID != "" && !strings.EqualFold(known.InstanceID, token.GetInstanceId()) {
		return nil, changedKey(link, "as another instance than the one Fleeto Connect remembered")
	}
	return token, nil
}

func changedKey(link Link, what string) error {
	return fmt.Errorf("%s answered %s, so the session was refused. This can mean that somebody else answers in its place.\n\n"+
		"Ask your admin whether the instance was installed again. Only when it was, let Fleeto Connect forget the old one and open the web interface again:\n\n%s",
		link.Instance, what, forgetCommand(link.Instance))
}

// signingKeyID is the id of a signing key as Fleeto shows it under Settings, Instance: the first 16 hex characters of its SHA-256.
func signingKeyID(key []byte) string {
	sum := sha256.Sum256(key)
	return hex.EncodeToString(sum[:])[:16]
}

// question is what the technician is asked before the web interface opens, or "" when the instance is known and the link is of the user whose
// links Fleeto Connect opened before.
func question(link Link, token *remote.ConnectToken, known pinned, key []byte) string {
	const last = "Choose No if you did not open it in Fleeto yourself: the page that opens could ask for a password of yours."
	what := fmt.Sprintf("Web interface: %s of %s\nOpened by: %s", strings.TrimPrefix(remote.WebInterface(token.GetKind()), "the "),
		shown(token.GetEndpointHostname()), shown(token.GetTechnicianName()))
	switch {
	case known.SigningKey == "":
		return fmt.Sprintf("Fleeto Connect opens a session of %s for the first time.\n\n%s\nSigning key id of the instance: %s\n\n"+
			"Fleeto Connect remembers the key and the user, and from then on refuses a session of this instance that is signed with another key. "+
			"Your admin sees the key id in Fleeto under Settings, Instance.\n\nOpen it? %s", link.Instance, what, signingKeyID(key), last)
	case !strings.EqualFold(known.UserID, token.GetTechnicianId()):
		return fmt.Sprintf("This link of %s belongs to another user than the last one (%s).\n\n%s\n\nOpen it? %s", link.Instance, shown(known.UserName), what, last)
	default:
		return ""
	}
}

// shown makes a name safe to show in a message: one line of printable characters, not too long.
func shown(name string) string {
	runes := []rune(strings.Map(func(r rune) rune {
		if !unicode.IsPrint(r) {
			return -1
		}
		return r
	}, name))
	if len(runes) > 80 {
		runes = append(runes[:80], '…')
	}
	if len(runes) == 0 {
		return "(no name)"
	}
	return string(runes)
}
