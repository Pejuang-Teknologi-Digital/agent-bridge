package phone

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"crypto/hmac"
	"crypto/pbkdf2"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"strings"
)

// Wire crypto, byte-for-byte the same as Tepi's Phone.cs and Tepi Android's Pc.kt.

const (
	// PBKDF2 salt and rounds (kept from Tepi so the Android clone needs no crypto change)
	Salt   = "tepi.phone.v1"
	Rounds = 60000
)

// Derive turns a pairing code (dashes ignored, upper-cased) into the 32-byte pairing key.
func Derive(code string) []byte {
	c := strings.ToUpper(strings.ReplaceAll(code, "-", ""))
	k, err := pbkdf2.Key(sha256.New, c, []byte(Salt), Rounds, 32)
	if err != nil {
		panic(err)
	}
	return k
}

// Sub is HMAC-SHA256(k, label): "enc" for AES, "mac" for HMAC.
func Sub(k []byte, label string) []byte {
	h := hmac.New(sha256.New, k)
	h.Write([]byte(label))
	return h.Sum(nil)
}

// Mac is lowercase hex HMAC-SHA256 with the "mac" subkey.
func Mac(k []byte, text string) string {
	h := hmac.New(sha256.New, Sub(k, "mac"))
	h.Write([]byte(text))
	return hex.EncodeToString(h.Sum(nil))
}

// Same compares two MACs in constant time.
func Same(a, b string) bool {
	return len(a) == len(b) && len(a) > 0 && subtle.ConstantTimeCompare([]byte(a), []byte(b)) == 1
}

// Seal is AES-256-CBC/PKCS7 with the "enc" subkey, random IV in front, standard base64.
func Seal(k []byte, plain string) string {
	iv := make([]byte, 16)
	if _, err := rand.Read(iv); err != nil {
		panic(err)
	}
	return SealIV(k, plain, iv)
}

// SealIV is Seal with a given IV (tests and golden vectors only).
func SealIV(k []byte, plain string, iv []byte) string {
	block, _ := aes.NewCipher(Sub(k, "enc"))
	data := []byte(plain)
	pad := 16 - len(data)%16
	data = append(data, bytes.Repeat([]byte{byte(pad)}, pad)...)
	out := make([]byte, 16+len(data))
	copy(out, iv)
	cipher.NewCBCEncrypter(block, iv).CryptBlocks(out[16:], data)
	return base64.StdEncoding.EncodeToString(out)
}

var errSealed = errors.New("phone: bad sealed text")

// Open reverses Seal.
func Open(k []byte, sealed string) (string, error) {
	all, err := base64.StdEncoding.DecodeString(sealed)
	if err != nil || len(all) < 32 || len(all)%16 != 0 {
		return "", errSealed
	}
	block, _ := aes.NewCipher(Sub(k, "enc"))
	data := make([]byte, len(all)-16)
	cipher.NewCBCDecrypter(block, all[:16]).CryptBlocks(data, all[16:])
	pad := int(data[len(data)-1])
	if pad < 1 || pad > 16 || pad > len(data) {
		return "", errSealed
	}
	for _, b := range data[len(data)-pad:] {
		if int(b) != pad {
			return "", errSealed
		}
	}
	return string(data[:len(data)-pad]), nil
}

// Signed is the request MAC input.
func Signed(path, time, nonce, body string) string {
	return "POST\n" + path + "\n" + time + "\n" + nonce + "\n" + body
}

// ReplyMac is the response MAC: over "reply\n<nonce>\n<sealed body>".
func ReplyMac(k []byte, nonce, sealed string) string { return Mac(k, "reply\n"+nonce+"\n"+sealed) }
