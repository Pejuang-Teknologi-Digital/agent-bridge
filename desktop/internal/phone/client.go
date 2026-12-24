package phone

import (
	"errors"
	"io"
	"net/http"
	"strconv"
	"strings"
	"time"

	"agentbridge/internal/ojson"
)

// Client is a phone-side caller, the same steps as Tepi Android's Pc.call():
// seal the JSON body, sign "POST\n<path>\n<time>\n<nonce>\n<sealed>", check the reply MAC, open.
// Used by tests and as executable documentation of the protocol.
type Client struct {
	Key  []byte
	Base string // http://ip:port or https://relay/x/<id>
	HTTP *http.Client
}

func (c *Client) Call(path string, body *ojson.Object) (*ojson.Object, error) {
	text := Seal(c.Key, ojson.String(body))
	tm := strconv.FormatInt(time.Now().UnixMilli(), 10)
	nonce := NewNonce()
	req, err := http.NewRequest("POST", c.Base+path, strings.NewReader(text))
	if err != nil {
		return nil, err
	}
	req.Header.Set("X-Tepi-Time", tm)
	req.Header.Set("X-Tepi-Nonce", nonce)
	req.Header.Set("X-Tepi-Mac", Mac(c.Key, Signed(path, tm, nonce, text)))
	hc := c.HTTP
	if hc == nil {
		hc = &http.Client{Timeout: 40 * time.Second}
	}
	resp, err := hc.Do(req)
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != 200 {
		return nil, errors.New("status " + strconv.Itoa(resp.StatusCode))
	}
	raw, err := io.ReadAll(resp.Body)
	if err != nil {
		return nil, err
	}
	if !Same(resp.Header.Get("X-Tepi-Mac"), ReplyMac(c.Key, nonce, string(raw))) {
		return nil, errors.New("bad reply mac")
	}
	plain, err := Open(c.Key, string(raw))
	if err != nil {
		return nil, err
	}
	o := ojson.ParseObject([]byte(plain))
	if o == nil {
		return nil, errors.New("bad reply json")
	}
	return o, nil
}
