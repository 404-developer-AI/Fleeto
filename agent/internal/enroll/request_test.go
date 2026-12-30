package enroll

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"encoding/hex"
	"net/http"
	"strings"
	"testing"
	"time"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// The same values are in EnrollmentProofTests on the server, so both sides provably derive the same key and sign the same bytes.
const (
	vectorPublicKey = "70819caea76ddff5e6d19a230e6eb6fbcb79697e662567b0e3eebb4d26a2d21a"
	vectorMessage   = "666c6565746f2d656e726f6c6c6d656e742d76310036663164336331652d356134622d346637652d396133312d326238663063316432653366003062" +
		"3661346532632d316433662d346135622d386337642d3965306631613262336334640003d66dd08835c1ca3f128cceacd1f31ac94163096b20f445ae" +
		"84285bc0832d72000000006b2f902000000000075bccbc000000000000002a"
)

func TestTheKeyOfATokenAndTheEnrollmentMessageAreThoseOfTheServer(t *testing.T) {
	_, key, err := tokenKey(testToken)
	if err != nil {
		t.Fatal(err)
	}
	if got := hex.EncodeToString(key.Public().(ed25519.PublicKey)); got != vectorPublicKey {
		t.Errorf("public key %s, want %s", got, vectorPublicKey)
	}
	at := timestamppb.New(time.Date(2026, 12, 26, 10, 0, 0, 123456700, time.UTC))
	if got := hex.EncodeToString(EnrollmentMessage(testInstance, testEndpoint, []byte("certificate"), at, 42)); got != vectorMessage {
		t.Errorf("message %s, want %s", got, vectorMessage)
	}
}

func TestTheTokenNeverLeavesTheEndpoint(t *testing.T) {
	ca := mustCA(t)
	g := newFakeGateway(t, ca, mustServerCert(t, ca, "127.0.0.1"))
	res, err := Enroll(context.Background(), newRequest(t, g.addr(), ca.Fingerprint()))
	if err != nil {
		t.Fatal(err)
	}
	secret := testToken[strings.LastIndex(testToken, "_")+1:]
	raw := make([]byte, 32)
	for i := range raw {
		raw[i] = byte(i)
	}
	if bytes.Contains(g.received, []byte(secret)) || bytes.Contains(g.received, raw) {
		t.Fatal("the request holds the secret of the token")
	}
	if res.MinimumConfigVersion != 7 || res.EnrolledAt.IsZero() {
		t.Fatalf("the result does not say from when signed work counts: %+v", res)
	}

	// Another key in the request needs another signature.
	var sent agentv1.EnrollRequest
	if err := proto.Unmarshal(g.received, &sent); err != nil {
		t.Fatal(err)
	}
	_, key, _ := tokenKey(testToken)
	changed := bytes.Clone(sent.GetSignedRequest())
	changed[len(changed)-1] ^= 1
	if ed25519.Verify(key.Public().(ed25519.PublicKey), join(requestContext, changed), sent.GetTokenSignature()) {
		t.Fatal("the signature counts for a changed request")
	}
}

func TestATokenOfTheFirstFormatIsStillSentAsItIs(t *testing.T) {
	req := newRequest(t, "x:1", "")
	req.Token = "fet_0123456789abcdef0123456789abcdef_oldsecret" // gitleaks:allow (test value, never a real token)
	message, err := buildRequest(req, []byte("csr"))
	if err != nil {
		t.Fatal(err)
	}
	if message.GetToken() != req.Token || string(message.GetCsrDer()) != "csr" || len(message.GetSignedRequest()) != 0 {
		t.Fatalf("unexpected request %v", message)
	}
}

func TestEnrollmentRefusesAMomentTheCADidNotSign(t *testing.T) {
	ca := mustCA(t)
	other := mustCA(t)
	cases := map[string]func(resp *agentv1.EnrollResponse){
		"no signature": func(resp *agentv1.EnrollResponse) { resp.EnrollmentCaSignature = nil },
		"nothing about it": func(resp *agentv1.EnrollResponse) {
			resp.EnrolledAt, resp.MinimumConfigVersion, resp.EnrollmentCaSignature = nil, 0, nil
		},
		"lower version":  func(resp *agentv1.EnrollResponse) { resp.MinimumConfigVersion-- },
		"earlier moment": func(resp *agentv1.EnrollResponse) { resp.EnrolledAt.Seconds-- },
		"signed by another key": func(resp *agentv1.EnrollResponse) {
			resp.EnrollmentCaSignature = other.SignMessage(EnrollmentMessage(resp.GetInstanceId(), resp.GetEndpointId(), resp.GetCertificateDer(),
				resp.GetEnrolledAt(), resp.GetMinimumConfigVersion()))
		},
		"of another certificate": func(resp *agentv1.EnrollResponse) {
			resp.EnrollmentCaSignature = ca.SignMessage(EnrollmentMessage(resp.GetInstanceId(), resp.GetEndpointId(), []byte("earlier"),
				resp.GetEnrolledAt(), resp.GetMinimumConfigVersion()))
		},
	}
	for name, tamper := range cases {
		t.Run(name, func(t *testing.T) {
			g := newFakeGateway(t, ca, mustServerCert(t, ca, "127.0.0.1"))
			g.respond = func(w http.ResponseWriter, req *agentv1.EnrollSignedRequest) {
				resp := signerResponse(t, ca, req, mustSigningKey(t), testKeyID)
				tamper(resp)
				writeResponse(w, resp)
			}
			if _, err := Enroll(context.Background(), newRequest(t, g.addr(), ca.Fingerprint())); err == nil ||
				!strings.Contains(err.Error(), "does not vouch for") {
				t.Fatalf("expected a refusal, got %v", err)
			}
		})
	}
}
