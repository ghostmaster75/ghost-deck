/* pair_crypto.h — hashing used by the pairing protocol (header only).
 *
 * Self-contained SHA-256 / HMAC-SHA256: no mbedTLS, because its API changes
 * between ESP32 Arduino core versions (mbedtls_md_hmac is gone in recent
 * ones). The same file is compiled and tested on a PC against the agent.
 *
 * The agent keeps SHA-256(token) (upper-case hex). The proof it sends in the
 * discovery reply is HMAC-SHA256(key = that hex string, msg = "nonce|host|port"),
 * lower-case hex. Only a party that knows the token can compute it. */
#pragma once

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

typedef struct { uint32_t h[8]; uint64_t len; uint8_t buf[64]; size_t n; } pc_sha_ctx;

static inline uint32_t pc_ror(uint32_t x, int r) { return (x >> r) | (x << (32 - r)); }

static inline void pc_sha256_block(pc_sha_ctx* s, const uint8_t* p) {
    static const uint32_t K[64] = {
        0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
        0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
        0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
        0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
        0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
        0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
        0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
        0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2};
    uint32_t w[64], v[8];
    for (int i = 0; i < 16; i++)
        w[i] = ((uint32_t)p[i*4] << 24) | ((uint32_t)p[i*4+1] << 16) | ((uint32_t)p[i*4+2] << 8) | p[i*4+3];
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = pc_ror(w[i-15], 7) ^ pc_ror(w[i-15], 18) ^ (w[i-15] >> 3);
        uint32_t s1 = pc_ror(w[i-2], 17) ^ pc_ror(w[i-2], 19) ^ (w[i-2] >> 10);
        w[i] = w[i-16] + s0 + w[i-7] + s1;
    }
    memcpy(v, s->h, sizeof(v));
    for (int i = 0; i < 64; i++) {
        uint32_t t1 = v[7] + (pc_ror(v[4], 6) ^ pc_ror(v[4], 11) ^ pc_ror(v[4], 25)) +
                      ((v[4] & v[5]) ^ (~v[4] & v[6])) + K[i] + w[i];
        uint32_t t2 = (pc_ror(v[0], 2) ^ pc_ror(v[0], 13) ^ pc_ror(v[0], 22)) +
                      ((v[0] & v[1]) ^ (v[0] & v[2]) ^ (v[1] & v[2]));
        v[7] = v[6]; v[6] = v[5]; v[5] = v[4]; v[4] = v[3] + t1;
        v[3] = v[2]; v[2] = v[1]; v[1] = v[0]; v[0] = t1 + t2;
    }
    for (int i = 0; i < 8; i++) s->h[i] += v[i];
}

static inline void pc_sha256_init(pc_sha_ctx* s) {
    static const uint32_t H0[8] = {0x6a09e667,0xbb67ae85,0x3c6ef372,0xa54ff53a,0x510e527f,0x9b05688c,0x1f83d9ab,0x5be0cd19};
    memcpy(s->h, H0, sizeof(H0));
    s->len = 0;
    s->n = 0;
}

static inline void pc_sha256_update(pc_sha_ctx* s, const uint8_t* d, size_t n) {
    s->len += n;
    while (n > 0) {
        size_t take = 64 - s->n < n ? 64 - s->n : n;
        memcpy(s->buf + s->n, d, take);
        s->n += take; d += take; n -= take;
        if (s->n == 64) { pc_sha256_block(s, s->buf); s->n = 0; }
    }
}

static inline void pc_sha256_final(pc_sha_ctx* s, uint8_t out[32]) {
    uint64_t bits = s->len * 8;
    uint8_t pad = 0x80;
    pc_sha256_update(s, &pad, 1);
    pad = 0;
    while (s->n != 56) pc_sha256_update(s, &pad, 1);
    uint8_t lenb[8];
    for (int i = 0; i < 8; i++) lenb[i] = (uint8_t)(bits >> (56 - i * 8));
    pc_sha256_update(s, lenb, 8);
    for (int i = 0; i < 8; i++) {
        out[i*4] = (uint8_t)(s->h[i] >> 24); out[i*4+1] = (uint8_t)(s->h[i] >> 16);
        out[i*4+2] = (uint8_t)(s->h[i] >> 8); out[i*4+3] = (uint8_t)s->h[i];
    }
}

static inline void pc_sha256(const uint8_t* d, size_t n, uint8_t out[32]) {
    pc_sha_ctx s; pc_sha256_init(&s); pc_sha256_update(&s, d, n); pc_sha256_final(&s, out);
}

static inline void pc_hmac_sha256(const uint8_t* key, size_t klen, const uint8_t* msg, size_t mlen, uint8_t out[32]) {
    uint8_t k[64] = {0}, ipad[64], opad[64], inner[32];
    if (klen > 64) pc_sha256(key, klen, k); else memcpy(k, key, klen);
    for (int i = 0; i < 64; i++) { ipad[i] = k[i] ^ 0x36; opad[i] = k[i] ^ 0x5c; }
    pc_sha_ctx s;
    pc_sha256_init(&s); pc_sha256_update(&s, ipad, 64); pc_sha256_update(&s, msg, mlen); pc_sha256_final(&s, inner);
    pc_sha256_init(&s); pc_sha256_update(&s, opad, 64); pc_sha256_update(&s, inner, 32); pc_sha256_final(&s, out);
}

static inline void pair_hex(const unsigned char* in, size_t n, char* out, const char* fmt) {
    for (size_t i = 0; i < n; i++) sprintf(out + i * 2, fmt, in[i]);
    out[n * 2] = 0;
}

/* out must hold 65 bytes. */
static inline bool pair_token_hash(const char* token, char* out) {
    unsigned char h[32];
    pc_sha256((const uint8_t*)token, strlen(token), h);
    pair_hex(h, 32, out, "%02X");
    return true;
}

/* out must hold 65 bytes. */
static inline bool pair_proof(const char* token, const char* msg, char* out) {
    char key[65];
    unsigned char h[32];
    pair_token_hash(token, key);
    pc_hmac_sha256((const uint8_t*)key, strlen(key), (const uint8_t*)msg, strlen(msg), h);
    pair_hex(h, 32, out, "%02x");
    return true;
}
