#pragma once
#include <stdint.h>
#include <stddef.h>
#include <string.h>
#include <stdio.h>

static const uint32_t SHA256_K[64] = {
    0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
    0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
    0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
    0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
    0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
    0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
    0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
    0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2
};

typedef struct {
    uint32_t state[8];
    uint64_t bitlen;
    uint8_t data[64];
    size_t datalen;
} Sha256Ctx;

static inline uint32_t rotr32(uint32_t x, uint32_t n) { return (x >> n) | (x << (32 - n)); }

static void sha256Transform(Sha256Ctx *ctx, const uint8_t data[64])
{
    uint32_t m[64];
    for (int i = 0; i < 16; i++)
        m[i] = ((uint32_t)data[i*4] << 24) | ((uint32_t)data[i*4+1] << 16) |
               ((uint32_t)data[i*4+2] << 8) | data[i*4+3];
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = rotr32(m[i-15], 7) ^ rotr32(m[i-15], 18) ^ (m[i-15] >> 3);
        uint32_t s1 = rotr32(m[i-2], 17) ^ rotr32(m[i-2], 19) ^ (m[i-2] >> 10);
        m[i] = m[i-16] + s0 + m[i-7] + s1;
    }
    uint32_t a=ctx->state[0], b=ctx->state[1], c=ctx->state[2], d=ctx->state[3];
    uint32_t e=ctx->state[4], f=ctx->state[5], g=ctx->state[6], h=ctx->state[7];
    for (int i = 0; i < 64; i++) {
        uint32_t S1 = rotr32(e, 6) ^ rotr32(e, 11) ^ rotr32(e, 25);
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t t1 = h + S1 + ch + SHA256_K[i] + m[i];
        uint32_t S0 = rotr32(a, 2) ^ rotr32(a, 13) ^ rotr32(a, 22);
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t t2 = S0 + maj;
        h = g; g = f; f = e; e = d + t1;
        d = c; c = b; b = a; a = t1 + t2;
    }
    ctx->state[0]+=a; ctx->state[1]+=b; ctx->state[2]+=c; ctx->state[3]+=d;
    ctx->state[4]+=e; ctx->state[5]+=f; ctx->state[6]+=g; ctx->state[7]+=h;
}

static void sha256Init(Sha256Ctx *ctx)
{
    ctx->datalen = 0; ctx->bitlen = 0;
    ctx->state[0]=0x6a09e667; ctx->state[1]=0xbb67ae85; ctx->state[2]=0x3c6ef372; ctx->state[3]=0xa54ff53a;
    ctx->state[4]=0x510e527f; ctx->state[5]=0x9b05688c; ctx->state[6]=0x1f83d9ab; ctx->state[7]=0x5be0cd19;
}

static void sha256Update(Sha256Ctx *ctx, const uint8_t *data, size_t len)
{
    for (size_t i = 0; i < len; i++) {
        ctx->data[ctx->datalen++] = data[i];
        if (ctx->datalen == 64) {
            sha256Transform(ctx, ctx->data);
            ctx->bitlen += 512;
            ctx->datalen = 0;
        }
    }
}

static void sha256Final(Sha256Ctx *ctx, uint8_t hash[32])
{
    size_t i = ctx->datalen;
    ctx->bitlen += ctx->datalen * 8;
    ctx->data[i++] = 0x80;
    if (i > 56) {
        while (i < 64) ctx->data[i++] = 0;
        sha256Transform(ctx, ctx->data);
        i = 0;
    }
    while (i < 56) ctx->data[i++] = 0;
    for (int j = 7; j >= 0; j--) ctx->data[56 + (7 - j)] = (uint8_t)(ctx->bitlen >> (j * 8));
    sha256Transform(ctx, ctx->data);
    for (int j = 0; j < 8; j++) {
        hash[j*4+0] = (ctx->state[j] >> 24) & 0xff;
        hash[j*4+1] = (ctx->state[j] >> 16) & 0xff;
        hash[j*4+2] = (ctx->state[j] >> 8) & 0xff;
        hash[j*4+3] = ctx->state[j] & 0xff;
    }
}

static void hmacSha256Hex(const char *key, const char *msg, char outHex[65])
{
    uint8_t kpad[64] = {0}, ipad[64], opad[64], inner[32], outer[32];
    size_t klen = strlen(key);
    if (klen > 64) {
        Sha256Ctx c; sha256Init(&c); sha256Update(&c, (const uint8_t *)key, klen); sha256Final(&c, kpad);
    } else {
        memcpy(kpad, key, klen);
    }
    for (int i = 0; i < 64; i++) { ipad[i] = kpad[i] ^ 0x36; opad[i] = kpad[i] ^ 0x5c; }

    Sha256Ctx c;
    sha256Init(&c); sha256Update(&c, ipad, 64); sha256Update(&c, (const uint8_t *)msg, strlen(msg)); sha256Final(&c, inner);
    sha256Init(&c); sha256Update(&c, opad, 64); sha256Update(&c, inner, 32); sha256Final(&c, outer);

    for (int i = 0; i < 32; i++) snprintf(outHex + i * 2, 3, "%02x", outer[i]);
    outHex[64] = '\0';
}

static void hmacSha256Raw(const uint8_t *key, size_t klen,
                        const uint8_t *msg, size_t mlen, uint8_t out[32])
{
    uint8_t kpad[64] = {0}, ipad[64], opad[64], inner[32], outer[32];
    if (klen > 64) {
        Sha256Ctx c; sha256Init(&c); sha256Update(&c, key, klen); sha256Final(&c, kpad);
    } else {
        memcpy(kpad, key, klen);
    }
    for (int i = 0; i < 64; i++) { ipad[i] = kpad[i] ^ 0x36; opad[i] = kpad[i] ^ 0x5c; }

    Sha256Ctx c;
    sha256Init(&c); sha256Update(&c, ipad, 64); sha256Update(&c, msg, mlen); sha256Final(&c, inner);
    sha256Init(&c); sha256Update(&c, opad, 64); sha256Update(&c, inner, 32); sha256Final(&c, outer);
    memcpy(out, outer, 32);
}

typedef struct {
    int active;
    uint8_t encKey[32];
    uint8_t macKey[32];
    uint64_t sendCounter;
    uint64_t recvCounter;
    uint64_t udpSendSeq;
} TcSessionCipher;

static void tcCipherInit(TcSessionCipher *cipher, const char *tokenHex, const char *nonceHex)
{
    char labelEnc[160], labelMac[160];
    snprintf(labelEnc, sizeof(labelEnc), "tc-enc:%s", nonceHex);
    snprintf(labelMac, sizeof(labelMac), "tc-mac:%s", nonceHex);

    const uint8_t *k = (const uint8_t *)tokenHex;
    size_t klen = strlen(tokenHex);
    hmacSha256Raw(k, klen, (const uint8_t *)labelEnc, strlen(labelEnc), cipher->encKey);
    hmacSha256Raw(k, klen, (const uint8_t *)labelMac, strlen(labelMac), cipher->macKey);
    cipher->sendCounter = 0;
    cipher->recvCounter = 0;
    cipher->udpSendSeq = 0;
    cipher->active = 1;
}

static void tcCipherXor(const uint8_t key[32], uint64_t counter,
                        const uint8_t *in, uint8_t *out, size_t len)
{
    uint8_t blockIn[40], blockKey[32];
    memcpy(blockIn, key, 32);
    size_t offset = 0;
    uint64_t blk = 0;
    while (offset < len) {
        uint64_t ctr = counter ^ blk;
        for (int i = 0; i < 8; i++) blockIn[32 + i] = (uint8_t)(ctr >> (i * 8));
        Sha256Ctx c; sha256Init(&c); sha256Update(&c, blockIn, sizeof(blockIn)); sha256Final(&c, blockKey);
        size_t take = len - offset < 32 ? len - offset : 32;
        for (size_t i = 0; i < take; i++) out[offset + i] = in[offset + i] ^ blockKey[i];
        offset += take;
        blk++;
    }
}

static void tcCipherTag16(const uint8_t macKey[32], uint64_t counter,
                          const uint8_t *ct, size_t ctLen, uint8_t tag16[16])
{
    uint8_t ctrLe[8];
    for (int i = 0; i < 8; i++) ctrLe[i] = (uint8_t)(counter >> (i * 8));

    uint8_t kpad[64] = {0}, ipad[64], opad[64], inner[32], outer[32];
    memcpy(kpad, macKey, 32);
    for (int i = 0; i < 64; i++) { ipad[i] = kpad[i] ^ 0x36; opad[i] = kpad[i] ^ 0x5c; }

    Sha256Ctx c;
    sha256Init(&c); sha256Update(&c, ipad, 64); sha256Update(&c, ctrLe, 8);
    if (ctLen > 0) sha256Update(&c, ct, ctLen);
    sha256Final(&c, inner);

    sha256Init(&c); sha256Update(&c, opad, 64); sha256Update(&c, inner, 32); sha256Final(&c, outer);
    memcpy(tag16, outer, 16);
}

static void b64Encode(const uint8_t *in, size_t len, char *out)
{
    static const char tbl[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    size_t i = 0, o = 0;
    while (i < len) {
        uint32_t a = in[i++];
        uint32_t b = i < len ? in[i++] : 0;
        uint32_t c = i < len ? in[i++] : 0;
        uint32_t triple = (a << 16) | (b << 8) | c;
        size_t rem = len - (i - (i > len ? 0 : 0)); /* handled below */
        (void)rem;
        out[o++] = tbl[(triple >> 18) & 0x3F];
        out[o++] = tbl[(triple >> 12) & 0x3F];
        out[o++] = tbl[(triple >> 6) & 0x3F];
        out[o++] = tbl[triple & 0x3F];
    }
    size_t mod = len % 3;
    if (mod == 1) { out[o - 1] = '='; out[o - 2] = '='; }
    else if (mod == 2) { out[o - 1] = '='; }
    out[o] = '\0';
}

static int b64Val(char c)
{
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '+') return 62;
    if (c == '/') return 63;
    return -1;
}

static int b64Decode(const char *in, size_t inLen, uint8_t *out, size_t outCap)
{
    if (inLen == 0) return 0;
    if (inLen % 4 != 0) return -1;

    size_t o = 0;
    for (size_t i = 0; i < inLen; i += 4) {
        int a = b64Val(in[i]);
        int b = b64Val(in[i + 1]);
        int c = in[i + 2] == '=' ? 0 : b64Val(in[i + 2]);
        int d = in[i + 3] == '=' ? 0 : b64Val(in[i + 3]);
        if (a < 0 || b < 0 || c < 0 || d < 0) return -1;

        uint32_t triple = ((uint32_t)a << 18) | ((uint32_t)b << 12) | ((uint32_t)c << 6) | (uint32_t)d;
        if (o >= outCap) return -1;
        out[o++] = (uint8_t)((triple >> 16) & 0xFF);
        if (in[i + 2] != '=') {
            if (o >= outCap) return -1;
            out[o++] = (uint8_t)((triple >> 8) & 0xFF);
        }
        if (in[i + 3] != '=') {
            if (o >= outCap) return -1;
            out[o++] = (uint8_t)(triple & 0xFF);
        }
    }
    return (int)o;
}

static int hexVal(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static int hexDecode16(const char *hex, uint8_t out[16])
{
    if (strlen(hex) != 32) return 0;
    for (int i = 0; i < 16; i++) {
        int hi = hexVal(hex[i * 2]);
        int lo = hexVal(hex[i * 2 + 1]);
        if (hi < 0 || lo < 0) return 0;
        out[i] = (uint8_t)((hi << 4) | lo);
    }
    return 1;
}

static int tcDecryptLine(TcSessionCipher *cipher, const char *wire, char *plainOut, size_t plainCap)
{
    if (!cipher->active || strncmp(wire, "CRYPT ", 6) != 0) return 0;

    const char *p1 = wire + 6;
    const char *colon1 = strchr(p1, ':');
    if (!colon1) return 0;
    const char *p2 = colon1 + 1;
    const char *colon2 = strchr(p2, ':');
    if (!colon2) return 0;
    const char *p3 = colon2 + 1;

    char *endPtr = NULL;
    unsigned long long ctr = strtoull(p1, &endPtr, 10);
    if (endPtr != colon1 || (uint64_t)ctr != cipher->recvCounter) return 0;

    uint8_t providedTag[16];
    if (!hexDecode16(p3, providedTag)) return 0;

    uint8_t ct[384];
    int ctLen = b64Decode(p2, (size_t)(colon2 - p2), ct, sizeof(ct));
    if (ctLen < 0 || (size_t)ctLen + 1 > plainCap) return 0;

    uint8_t expectedTag[16];
    tcCipherTag16(cipher->macKey, (uint64_t)ctr, ct, (size_t)ctLen, expectedTag);

    uint8_t diff = 0;
    for (int i = 0; i < 16; i++) diff |= (uint8_t)(expectedTag[i] ^ providedTag[i]);
    if (diff != 0) return 0;

    tcCipherXor(cipher->encKey, (uint64_t)ctr, ct, (uint8_t *)plainOut, (size_t)ctLen);
    plainOut[ctLen] = '\0';
    cipher->recvCounter++;
    return 1;
}