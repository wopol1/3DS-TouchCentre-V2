/*
- 3DS TouchCentre: turns the bottom screen into a Wi-Fi macro deck, live keyboard, and controller.
- See docs/protocol.md. Gestures and macros are handled by the companion app.
 */
#include <3ds.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <arpa/inet.h>
#include <fcntl.h>  
#include <stdarg.h>
#include <sys/socket.h>
#include "hmac.h"
#include "net.h"
#include "ui.h"
#include <unistd.h>

#define CONFIG_PATH "sdmc:/3ds/3ds-touchcentre.cfg"
#define PROFILES_PATH "sdmc:/3ds/touchcentre-profiles.b64"
static FILE *syncWriteFile = NULL;
static FILE *syncReadFile = NULL;

static void closeSyncFiles(void)
{
    if (syncWriteFile) { fclose(syncWriteFile); syncWriteFile = NULL; }
    if (syncReadFile) { fclose(syncReadFile); syncReadFile = NULL; }
}
#define TOKEN_MAX 40

#define DISCOVERY_INTERVAL_MS 1000
#define SAVED_HOST_AFTER_MS 2500
#define LINK_TIMEOUT_MS 15000
#define PING_INTERVAL_MS 1000
#define STICK_DEADZONE 12
#define GAME_DEADZONE 10
#define GAME_QUIT_HOLD_MS 1500
#define KEY_REPEAT_DELAY_MS 420
#define KEY_REPEAT_INTERVAL_MS 60
#define STATUS_POLL_MS 3000
#define IDLE_SLEEP_MS (2 * 60 * 1000)
#define HOSTS_PATH "sdmc:/3ds/3ds-touchcentre-hosts.cfg"
#define AUTO_CONNECT_DELAY_MS 1500
#define MAX_SAVED_HOSTS 8

typedef struct {
    char name[TC_NAME_MAX];
    char host[TC_HOST_MAX];
    char token[TOKEN_MAX];
} SavedHost;

static SavedHost savedHosts[MAX_SAVED_HOSTS];
static int savedHostCount;

static DiscoveredHost discovered[MAX_HOSTS];
static int discoveredCount;
static int selectedHost;
static u64 firstDiscoveredAt;
static bool autoConnectAllowed = true;
static char targetName[TC_NAME_MAX];

typedef enum { STATE_SEARCHING, STATE_CONNECTING, STATE_HANDSHAKE, STATE_CONNECTED, STATE_ERROR } State;

typedef struct {
    char host[TC_HOST_MAX];
    int port;
    char token[TOKEN_MAX];
} Settings;

static State state;
static Settings settings = { "", TC_PORT, "-" };
static Connection conn;
static TcSessionCipher g_cipher;
static char pendingNonce[40];
static char pendingPin[8];

static void resetCipher(void)
{
    g_cipher.active = 0;
    pendingNonce[0] = '\0';
    memset(pendingPin, 0, sizeof(pendingPin));
}

static int discoveryFd = -1;
static DeckButton deck[DECK_BUTTONS];
static View view = VIEW_DECK;
static bool screenOff;
static char pcName[TC_NAME_MAX];
static char profileName[32] = "Default";
static bool darkTheme = true;
static bool needsRedraw = true;
static u8 cachedBat;
static u8 cachedWifi;
static u64 lastStatusPoll;
static u64 lastInputMs;
static char repeatKey[16];
static u64 repeatNextMs;
static char errorMessage[128];
static char targetHost[TC_HOST_MAX];
static int targetPort;
static u64 stateSince, lastReceived, lastPing, lastDiscovery;

/* What has already been reported, so only changes are sent. */
static bool isNew3ds;
static u64 lastMotionSend;
static aptHookCookie aptCookie;
static bool inSwkbd;
static bool haveNet;
static u32 sentMask;
static int sentStick[4];
static Hit activeHit = { HIT_NONE, -1 };
static bool touching;
static char modeError[96];
static u64 quitHeldSince;
static bool haveLcd;
static bool haveIrrst;
static bool backlightOff;
static int udpFd = -1;
static struct sockaddr_in udpAddr;
static uint8_t sdTokenKey[32];
static bool haveSdTokenKey;

static void tcSend(Connection *c, const char *fmt, ...)
{
    char plain[256];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(plain, sizeof(plain), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    if (n >= (int)sizeof(plain)) n = (int)sizeof(plain) - 1;

    if (!g_cipher.active) {
        connSend(c, "%s", plain);
        return;
    }

    uint8_t ct[256], tag[16];
    char b64[360], tagHex[33];
    uint64_t ctr = g_cipher.sendCounter++;
    tcCipherXor(g_cipher.encKey, ctr, (const uint8_t *)plain, ct, (size_t)n);
    tcCipherTag16(g_cipher.macKey, ctr, ct, (size_t)n, tag);
    b64Encode(ct, (size_t)n, b64);
    for (int i = 0; i < 16; i++) sprintf(tagHex + i * 2, "%02x", tag[i]);
    tagHex[32] = '\0';

    connSend(c, "CRYPT %llu:%s:%s", (unsigned long long)ctr, b64, tagHex);
}

static bool isGameView(View v)
{
    return v == VIEW_GAME;
}

static void setBacklight(bool on)
{
    if (!haveLcd || backlightOff == !on) return;
    if (on) GSPLCD_PowerOnBacklight(GSPLCD_SCREEN_BOTH);
    else GSPLCD_PowerOffBacklight(GSPLCD_SCREEN_BOTH);
    backlightOff = !on;
}

static void udpClose(void)
{
    if (udpFd >= 0) {
        close(udpFd);
        udpFd = -1;
    }
}

static void udpOpen(const char *host)
{
    udpClose();
    udpFd = socket(AF_INET, SOCK_DGRAM, 0);
    if (udpFd < 0) return;
    fcntl(udpFd, F_SETFL, O_NONBLOCK);
    memset(&udpAddr, 0, sizeof(udpAddr));
    udpAddr.sin_family = AF_INET;
    udpAddr.sin_port = htons(TC_PORT);
    if (!inet_aton(host, &udpAddr.sin_addr)) udpClose();
}

static void udpSend(const char *fmt, ...)
{
    if (udpFd < 0) return;
    char plain[128];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(plain, sizeof(plain), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    if (n >= (int)sizeof(plain)) n = (int)sizeof(plain) - 1;

    if (!g_cipher.active) {
        sendto(udpFd, plain, (size_t)n, 0, (struct sockaddr *)&udpAddr, sizeof(udpAddr));
        return;
    }

    uint64_t seq = ++g_cipher.udpSendSeq;
    uint8_t tag[16];
    tcCipherTag16(g_cipher.macKey, seq | (1ULL << 63), (const uint8_t *)plain, (size_t)n, tag);

    char tagHex[33];
    for (int i = 0; i < 16; i++) sprintf(tagHex + i * 2, "%02x", tag[i]);
    tagHex[32] = '\0';

    char wire[256];
    int wn = snprintf(wire, sizeof(wire), "U %llu:%s:%s", (unsigned long long)seq, tagHex, plain);
    if (wn > 0) {
        if (wn >= (int)sizeof(wire)) wn = (int)sizeof(wire) - 1;
        sendto(udpFd, wire, (size_t)wn, 0, (struct sockaddr *)&udpAddr, sizeof(udpAddr));
    }
}

static void initSdTokenKey(void)
{
    u64 unique = 0;
    if (R_FAILED(CFGU_GenHashConsoleUnique(0x3D57C, &unique))) return;

    uint8_t msg[20];
    memcpy(msg, "tc-sd-key:", 10);
    for (int i = 0; i < 8; i++) msg[10 + i] = (uint8_t)(unique >> (i * 8));
    msg[18] = 'v'; msg[19] = '1';

    Sha256Ctx ctx;
    sha256Init(&ctx);
    sha256Update(&ctx, msg, sizeof(msg));
    sha256Final(&ctx, sdTokenKey);
    haveSdTokenKey = true;
}

static void encodeSdToken(const char *plain, char *out, size_t outSize)
{
    if (!haveSdTokenKey || !plain[0] || !strcmp(plain, "-")) {
        snprintf(out, outSize, "%s", plain);
        return;
    }
    size_t len = strlen(plain);
    if (len > 32) len = 32;
    if (4 + len * 2 + 1 > outSize) {
        snprintf(out, outSize, "%s", plain);
        return;
    }
    memcpy(out, "enc:", 4);
    for (size_t i = 0; i < len; i++) {
        uint8_t b = (uint8_t)plain[i] ^ sdTokenKey[i];
        sprintf(out + 4 + i * 2, "%02x", b);
    }
    out[4 + len * 2] = '\0';
}

static void decodeSdToken(const char *stored, char *out, size_t outSize)
{
    if (!haveSdTokenKey || strncmp(stored, "enc:", 4) != 0) {
        snprintf(out, outSize, "%.39s", stored);
        return;
    }
    const char *hex = stored + 4;
    size_t hexLen = strlen(hex);
    if (hexLen == 0 || (hexLen % 2) != 0 || (hexLen / 2) >= outSize || (hexLen / 2) > 32) {
        snprintf(out, outSize, "-");
        return;
    }
    size_t len = hexLen / 2;
    for (size_t i = 0; i < len; i++) {
        int hi = hexVal(hex[i * 2]);
        int lo = hexVal(hex[i * 2 + 1]);
        if (hi < 0 || lo < 0) { snprintf(out, outSize, "-"); return; }
        out[i] = (char)(((hi << 4) | lo) ^ sdTokenKey[i]);
    }
    out[len] = '\0';
}

static void loadSettings(void)
{
    FILE *f = fopen(CONFIG_PATH, "r");
    if (!f) return;
    char line[128];
    while (fgets(line, sizeof(line), f)) {
        line[strcspn(line, "\r\n")] = '\0';
        if (!strncmp(line, "host=", 5)) snprintf(settings.host, sizeof(settings.host), "%.63s", line + 5);
        else if (!strncmp(line, "port=", 5)) settings.port = atoi(line + 5);
        else if (!strncmp(line, "token=", 6)) decodeSdToken(line + 6, settings.token, sizeof(settings.token));    }
    fclose(f);
    if (settings.port <= 0 || settings.port > 65535) settings.port = TC_PORT;
    if (!settings.token[0]) strcpy(settings.token, "-");
}

static void saveSettings(void)
{
    mkdir("sdmc:/3ds", 0777);
    FILE *f = fopen(CONFIG_PATH, "w");
    if (!f) return;
    char encTok[96];
    encodeSdToken(settings.token, encTok, sizeof(encTok));
    fprintf(f, "host=%s\nport=%d\ntoken=%s\n", settings.host, settings.port, encTok);
    fclose(f);
}

static void loadSavedHosts(void)
{
    savedHostCount = 0;
    FILE *f = fopen(HOSTS_PATH, "r");
    if (!f) return;
    char line[256];
    while (savedHostCount < MAX_SAVED_HOSTS && fgets(line, sizeof(line), f)) {
        line[strcspn(line, "\r\n")] = '\0';
        char *p1 = strchr(line, '|');
        char *p2 = p1 ? strchr(p1 + 1, '|') : NULL;
        if (!p1 || !p2) continue;
        decodeSdToken(p2 + 1, savedHosts[savedHostCount].token, sizeof(savedHosts[0].token));
        *p1 = '\0'; *p2 = '\0';
        snprintf(savedHosts[savedHostCount].name, sizeof(savedHosts[0].name), "%.63s", line);
        snprintf(savedHosts[savedHostCount].host, sizeof(savedHosts[0].host), "%.63s", p1 + 1);
        savedHostCount++;
    }
    fclose(f);
}

static void saveSavedHosts(void)
{
    mkdir("sdmc:/3ds", 0777);
    FILE *f = fopen(HOSTS_PATH, "w");
    if (!f) return;
    for (int i = 0; i < savedHostCount; i++) {
        char encTok[96];
        encodeSdToken(savedHosts[i].token, encTok, sizeof(encTok));
        fprintf(f, "%s|%s|%s\n", savedHosts[i].name, savedHosts[i].host, encTok);
    }
    fclose(f);
}

static const char *findToken(const char *name, const char *host)
{
    for (int i = 0; i < savedHostCount; i++) {
        if ((name[0] && !strcmp(savedHosts[i].name, name)) || !strcmp(savedHosts[i].host, host))
            return savedHosts[i].token;
    }
    return "-";
}

static void storeToken(const char *name, const char *host, const char *token)
{
    if (!token[0] || !strcmp(token, "-")) return;
    for (int i = 0; i < savedHostCount; i++) {
        if ((name[0] && !strcmp(savedHosts[i].name, name)) || !strcmp(savedHosts[i].host, host)) {
            snprintf(savedHosts[i].name, sizeof(savedHosts[0].name), "%s", name);
            snprintf(savedHosts[i].host, sizeof(savedHosts[0].host), "%s", host);
            snprintf(savedHosts[i].token, sizeof(savedHosts[0].token), "%s", token);
            saveSavedHosts();
            return;
        }
    }
    if (savedHostCount < MAX_SAVED_HOSTS) {
        snprintf(savedHosts[savedHostCount].name, sizeof(savedHosts[0].name), "%s", name);
        snprintf(savedHosts[savedHostCount].host, sizeof(savedHosts[0].host), "%s", host);
        snprintf(savedHosts[savedHostCount].token, sizeof(savedHosts[0].token), "%s", token);
        savedHostCount++;
        saveSavedHosts();
    }
}

static void resetDeck(void)
{
    for (int i = 0; i < DECK_BUTTONS; i++) {
        snprintf(deck[i].label, sizeof(deck[i].label), "%d", i + 1);
        deck[i].rgb = 0xFFFFFF;
    }
}

static void resetInput(void)
{
    sentMask = 0;
    memset(sentStick, 0, sizeof(sentStick));
    activeHit.kind = HIT_NONE;
    activeHit.id = -1;
    touching = false;
    screenOff = false;
    setBacklight(true);
    modeError[0] = '\0';
    quitHeldSince = 0;
    repeatKey[0] = '\0';
}

static void enterState(State next)
{
    state = next;
    stateSince = osGetTime();
    needsRedraw = true;
}

static void startSearching(bool allowAuto)
{
    screenOff = false;
    setBacklight(true);
    closeSyncFiles();
    resetCipher();
    connClose(&conn);
    udpClose();
    discoveryClose(&discoveryFd);
    discoveryFd = discoveryOpen();
    lastDiscovery = 0;
    discoveredCount = 0;
    selectedHost = 0;
    firstDiscoveredAt = 0;
    autoConnectAllowed = allowAuto;
    enterState(STATE_SEARCHING);
}

static void onAptHook(APT_HookType hook, void *param)
{
    (void)param;
    if (inSwkbd) return;
    switch (hook) {
    case APTHOOK_ONSUSPEND:
    case APTHOOK_ONSLEEP:
        screenOff = false;
        setBacklight(true);
        closeSyncFiles();
        resetCipher();
        connClose(&conn);
        udpClose();
        discoveryClose(&discoveryFd);
        HIDUSER_DisableGyroscope();
        HIDUSER_DisableAccelerometer();
        if (haveIrrst) { irrstExit(); haveIrrst = false; }
        if (haveLcd) { gspLcdExit(); haveLcd = false; }
        break;
    case APTHOOK_ONRESTORE:
    case APTHOOK_ONWAKEUP:
        needsRedraw = true;
        haveLcd = R_SUCCEEDED(gspLcdInit());
        haveIrrst = R_SUCCEEDED(irrstInit());
        HIDUSER_EnableAccelerometer();
        HIDUSER_EnableGyroscope();
        if (haveNet) startSearching(true);
        break;
    default:
        break;
    }
}

static void fail(const char *message)
{
    screenOff = false;
    setBacklight(true);
    closeSyncFiles();
    resetCipher();
    connClose(&conn);
    udpClose();
    discoveryClose(&discoveryFd);
    snprintf(errorMessage, sizeof(errorMessage), "%s", message);
    enterState(STATE_ERROR);
}

static void startConnecting(const char *host, int port, const char *name)
{
    discoveryClose(&discoveryFd);
    snprintf(targetHost, sizeof(targetHost), "%s", host);
    snprintf(targetName, sizeof(targetName), "%s", name ? name : "");
    snprintf(settings.token, sizeof(settings.token), "%.39s", findToken(targetName, targetHost));
    targetPort = port;
    if (!connOpen(&conn, host, port)) {
        fail("Could not open a connection");
        resetCipher();
        return;
    }
    enterState(STATE_CONNECTING);   
}

static void promptManualAddress(void)
{
    SwkbdState keyboard;
    char text[TC_HOST_MAX] = "";
    swkbdInit(&keyboard, SWKBD_TYPE_NUMPAD, 2, 15);
    swkbdSetNumpadKeys(&keyboard, L'.', 0);
    swkbdSetHintText(&keyboard, "Computer's IP address");
    if (settings.host[0]) swkbdSetInitialText(&keyboard, settings.host);
    swkbdSetValidation(&keyboard, SWKBD_NOTEMPTY_NOTBLANK, 0, 0);
    inSwkbd = true;
    SwkbdButton btn = swkbdInputText(&keyboard, text, sizeof(text));
    inSwkbd = false;
    needsRedraw = true;
    if (btn == SWKBD_BUTTON_CONFIRM)
        startConnecting(text, TC_PORT, "");
}

static void promptPin(void)
{
    SwkbdState keyboard;
    char pin[8] = "";
    swkbdInit(&keyboard, SWKBD_TYPE_NUMPAD, 2, 6);
    swkbdSetHintText(&keyboard, "PIN shown by the companion app");
    swkbdSetValidation(&keyboard, SWKBD_FIXEDLEN, 0, 0);
    inSwkbd = true;
    SwkbdButton btn = swkbdInputText(&keyboard, pin, sizeof(pin));
    inSwkbd = false;
    needsRedraw = true;
    if (btn != SWKBD_BUTTON_CONFIRM) {
        fail("Pairing cancelled");
        return;
    }
    snprintf(pendingPin, sizeof(pendingPin), "%.7s", pin);
    char msg[64], hex[65];
    snprintf(msg, sizeof(msg), "tc-pin:%s", pendingNonce);
    hmacSha256Hex(pendingPin, msg, hex);
    connSend(&conn, "PINAUTH %s", hex);
    lastReceived = osGetTime();
}

static void handleLine(const char *line)
{
    lastReceived = osGetTime();
    if (!strncmp(line, "CHALLENGE ", 10)) {
        resetCipher();
        snprintf(pendingNonce, sizeof(pendingNonce), "%.39s", line + 10);
        if (!strcmp(settings.token, "-")) {
            connSend(&conn, "AUTH -");
        } else {
            char hex[65];
            hmacSha256Hex(settings.token, pendingNonce, hex);
            connSend(&conn, "AUTH %s", hex);
        }
    } else if (!strcmp(line, "NEEDPIN")) {
        promptPin();
    } else if (!strncmp(line, "PAIR_OK ", 8)) {
        TcSessionCipher pinCipher;
        tcCipherInit(&pinCipher, pendingPin, pendingNonce);
        memset(pendingPin, 0, sizeof(pendingPin));
        char plain[128];
        if (!tcDecryptLine(&pinCipher, line + 8, plain, sizeof(plain)) || strncmp(plain, "TOKEN ", 6) != 0) {
            fail("Pairing verification failed");
            return;
        }
        snprintf(settings.token, sizeof(settings.token), "%.39s", plain + 6);
    } else if (!strncmp(line, "TOKEN ", 6)) {
        snprintf(settings.token, sizeof(settings.token), "%.39s", line + 6);
    } else if (!strncmp(line, "OK ", 3)) {
        snprintf(pcName, sizeof(pcName), "%.63s", line + 3);
        storeToken(pcName, targetHost, settings.token);
        snprintf(settings.host, sizeof(settings.host), "%s", targetHost);
        settings.port = targetPort;
        saveSettings();
        if (pendingNonce[0]) {
            tcCipherInit(&g_cipher, settings.token, pendingNonce);
            pendingNonce[0] = '\0';
        }
        udpOpen(targetHost);
        resetInput();
        view = VIEW_DECK;
        lastPing = 0;
        lastStatusPoll = 0;
        lastInputMs = osGetTime();
        enterState(STATE_CONNECTED);
    } else if (!strncmp(line, "DENY ", 5)) {
        char message[128];
        snprintf(message, sizeof(message), "Refused: %.100s", line + 5);
        fail(message);
    } else if (!strncmp(line, "MODE game ", 10)) {
        snprintf(modeError, sizeof(modeError), "%.95s", strcmp(line + 10, "ok") ? line + 10 : "");
        needsRedraw = true;
    } else if (!strncmp(line, "BTN ", 4)) {
        int id = -1, consumed = 0;
        unsigned int rgb = 0;
        needsRedraw = true;
        if (sscanf(line + 4, "%d %6x %n", &id, &rgb, &consumed) >= 2 && id >= 0 && id < DECK_BUTTONS) {
            deck[id].rgb = rgb;
            snprintf(deck[id].label, sizeof(deck[id].label), "%.63s", consumed ? line + 4 + consumed : "");
        }
    } else if (!strncmp(line, "PROF ", 5)) {
        snprintf(profileName, sizeof(profileName), "%.31s", line + 5);
        needsRedraw = true;
    } else if (!strncmp(line, "THEME ", 6)) {
        darkTheme = strcmp(line + 6, "light") != 0;
        uiSetTheme(darkTheme);
        needsRedraw = true;
    } else if (!strcmp(line, "PSAVE_BEGIN")) {
        if (syncWriteFile) fclose(syncWriteFile);
        mkdir("sdmc:/3ds", 0777);
        syncWriteFile = fopen(PROFILES_PATH, "w");
    } else if (!strncmp(line, "PSAVE_CHUNK ", 12)) {
        if (syncWriteFile) fputs(line + 12, syncWriteFile);
    } else if (!strcmp(line, "PSAVE_END")) {
        if (syncWriteFile) { fclose(syncWriteFile); syncWriteFile = NULL; }
    } else if (!strcmp(line, "PLOAD")) {
        if (syncReadFile) fclose(syncReadFile);
        syncReadFile = fopen(PROFILES_PATH, "r");
        if (!syncReadFile) tcSend(&conn, "PLOAD_END");
    }
}

static u32 buttonMask(u32 held)
{
    /* Order must match docs/protocol.md. */
    static const u32 keys[] = {
        KEY_A, KEY_B, KEY_X, KEY_Y, KEY_L, KEY_R, KEY_ZL, KEY_ZR,
        KEY_DUP, KEY_DDOWN, KEY_DLEFT, KEY_DRIGHT, KEY_START, KEY_SELECT
    };
    u32 mask = 0;
    for (unsigned i = 0; i < sizeof(keys) / sizeof(keys[0]); i++)
        if (held & keys[i]) mask |= 1u << i;
    return mask;
}

static int deadzone(int value)
{
    return abs(value) < STICK_DEADZONE ? 0 : value;
}

static void releaseTouch(void)
{
    if (!touching) return;
    if (activeHit.kind == HIT_BUTTON) tcSend(&conn, "V %d 0", activeHit.id);
    needsRedraw = true;
    touching = false;
    activeHit.kind = HIT_NONE;
    activeHit.id = -1;
    repeatKey[0] = '\0';
}

static void switchView(View next)
{
    bool wasGame = isGameView(view);
    bool nowGame = isGameView(next);
    view = next;
    needsRedraw = true;
    if (wasGame == nowGame) return;
    modeError[0] = '\0';
    quitHeldSince = 0;
    tcSend(&conn, "M %s", nowGame ? "game" : "pad");
    /* The computer forgets what was held when the mode changes, so report it again. */
    sentMask = 0;
    memset(sentStick, 0, sizeof(sentStick));
}

static void sendInput(u32 down, u32 held, bool newKeys)
{
    bool active = (held & KEY_TOUCH) != 0;
    if (view == VIEW_DECK) {
        if (down & KEY_L) { tcSend(&conn, "PAGE -1"); active = true; }
        if (down & KEY_R) { tcSend(&conn, "PAGE 1"); active = true; }
        if (down & KEY_ZL) { tcSend(&conn, "PROF -1"); active = true; }
        if (down & KEY_ZR) { tcSend(&conn, "PROF 1"); active = true; }
        held &= ~(KEY_L | KEY_R | KEY_ZL | KEY_ZR);
    }

    u32 mask = buttonMask(held);
    if (mask != sentMask) {
        active = true;
        tcSend(&conn, "K %lx", (unsigned long)mask);
        sentMask = mask;
    }

    circlePosition circle = { 0, 0 }, cstick = { 0, 0 };
    hidCircleRead(&circle);
    if (isNew3ds) hidCstickRead(&cstick);
    int stick[4] = { deadzone(circle.dx), deadzone(circle.dy), deadzone(cstick.dx), deadzone(cstick.dy) };
    if (isGameView(view)) {
        u64 now = osGetTime();
        if (now - lastMotionSend >= 16) {
            accelVector accel;
            angularRate gyro;
            hidAccelRead(&accel);
            hidGyroRead(&gyro);
            udpSend("G %d %d %d %d %d %d",
                accel.x, accel.y, accel.z,
                gyro.x, gyro.y, gyro.z);
            lastMotionSend = now;
        }
        /* Games want a round dead zone, or diagonals snap to the axes. */
        bool circleIdle = circle.dx * circle.dx + circle.dy * circle.dy < GAME_DEADZONE * GAME_DEADZONE;
        bool cstickIdle = cstick.dx * cstick.dx + cstick.dy * cstick.dy < GAME_DEADZONE * GAME_DEADZONE;
        stick[0] = circleIdle ? 0 : circle.dx;
        stick[1] = circleIdle ? 0 : circle.dy;
        stick[2] = cstickIdle ? 0 : cstick.dx;
        stick[3] = cstickIdle ? 0 : cstick.dy;
    }
    if (memcmp(stick, sentStick, sizeof(stick)) != 0) {
        active = true;
        udpSend("A %d %d %d %d", stick[0], stick[1], stick[2], stick[3]);
        memcpy(sentStick, stick, sizeof(stick));
    }

    if (active) lastInputMs = osGetTime();

    if (!(held & KEY_TOUCH)) {
        releaseTouch();
        return;
    }

    /* When screens are off, any tap wakes them without triggering a button underneath. */
    if (screenOff) {
        needsRedraw = true;
        if (newKeys) {
            screenOff = false;
            setBacklight(true);
            touching = true;
            activeHit.kind = HIT_NONE;
            activeHit.id = -1;
        }
        return;
    }

    touchPosition touch;
    hidTouchRead(&touch);

    /* A touch belongs to wherever it started until the stylus lifts. */
    if (!touching) {
        if (!newKeys) return;
        touching = true;
        activeHit = uiHitTest(view, touch.px, touch.py);
        if (activeHit.kind == HIT_BUTTON) {
            needsRedraw = true;
            tcSend(&conn, "V %d 1", activeHit.id);
        } else if (activeHit.kind == HIT_SWITCH_VIEW) {
            switchView((View)activeHit.id);
        } else if (activeHit.kind == HIT_DISCONNECT) {
            startSearching(false);
            return;
        } else if (activeHit.kind == HIT_SLEEP) {
            screenOff = true;
            setBacklight(false);
        } else if (activeHit.kind == HIT_KEY) {
            needsRedraw = true;
            bool isSpecial = false;
            const char *out = uiKeyboardPress(activeHit.id, &isSpecial);
            if (out) {
                if (isSpecial) {
                    tcSend(&conn, "KEY %s", out);
                    if (!strcmp(out, "backspace") || !strcmp(out, "left") ||
                        !strcmp(out, "right") || !strcmp(out, "up") || !strcmp(out, "down")) {
                        snprintf(repeatKey, sizeof(repeatKey), "%.15s", out);
                        repeatNextMs = osGetTime() + KEY_REPEAT_DELAY_MS;
                    }
                } else {
                    tcSend(&conn, "S %s", out);
                }
            }
        }
    } else if (activeHit.kind == HIT_KEY && repeatKey[0]) {
        u64 now = osGetTime();
        if (now >= repeatNextMs) {
            tcSend(&conn, "KEY %s", repeatKey);
            repeatNextMs = now + KEY_REPEAT_INTERVAL_MS;
        }
    }
}

static void update(u32 down, u32 held)
{
    u64 now = osGetTime();

    switch (state) {
    case STATE_SEARCHING: {
        if (down & KEY_X) {
            promptManualAddress();
            break;
        }
        if (discoveredCount > 0) {
            if (down & KEY_DUP)   { selectedHost = (selectedHost + discoveredCount - 1) % discoveredCount; needsRedraw = true; }
            if (down & KEY_DDOWN) { selectedHost = (selectedHost + 1) % discoveredCount; needsRedraw = true; }
            if (down & KEY_A) {
                startConnecting(discovered[selectedHost].host, discovered[selectedHost].port, discovered[selectedHost].name);
                break;
            }
        }
        if (down & KEY_TOUCH) {
            touchPosition touch;
            hidTouchRead(&touch);
            int hit = uiHitTestPicker(touch.px, touch.py, discoveredCount);
            if (hit == -2) { promptManualAddress(); break; }
            if (hit >= 0 && hit < discoveredCount) {
                startConnecting(discovered[hit].host, discovered[hit].port, discovered[hit].name);
                break;
            }
        }
        if (discoveryFd < 0) {
            discoveryFd = discoveryOpen();
            break;
        }
        if (now - lastDiscovery >= DISCOVERY_INTERVAL_MS) {
            discoverySend(discoveryFd);
            lastDiscovery = now;
        }
        char host[TC_HOST_MAX], name[TC_NAME_MAX];
        int port;
        while (discoveryReceive(discoveryFd, host, sizeof(host), &port, name, sizeof(name))) {
            int found = -1;
            for (int i = 0; i < discoveredCount; i++) {
                if (!strcmp(discovered[i].host, host)) { found = i; break; }
            }
            if (found < 0 && discoveredCount < MAX_HOSTS) {
                found = discoveredCount++;
                if (discoveredCount == 1) firstDiscoveredAt = now;
            }
            if (found >= 0) {
                snprintf(discovered[found].host, sizeof(discovered[0].host), "%s", host);
                snprintf(discovered[found].name, sizeof(discovered[0].name), "%s", name);
                discovered[found].port = port;
                discovered[found].paired = strcmp(findToken(name, host), "-") != 0;
                needsRedraw = true;
            }
        }
        if (autoConnectAllowed && discoveredCount == 1 && firstDiscoveredAt &&
            now - firstDiscoveredAt >= AUTO_CONNECT_DELAY_MS) {
            startConnecting(discovered[0].host, discovered[0].port, discovered[0].name);
        }
        break;
    }

    case STATE_CONNECTING: {
        int result = connPoll(&conn);
        if (result > 0) {
            u8 model = 0;
            bool haveModel = R_SUCCEEDED(CFGU_GetSystemModel(&model));
            static const char *names[] = { "3DS", "3DS XL", "New 3DS", "2DS", "New 3DS XL", "New 2DS XL" };
            connSend(&conn, "HELLO 2 %s",
                     haveModel && model < 6 ? names[model] : "Nintendo 3DS");
            lastReceived = now;
            enterState(STATE_HANDSHAKE);
        } else if (result < 0) {
            fail("No answer from the computer");
        }
        break;
    }

    case STATE_HANDSHAKE:
    case STATE_CONNECTED: {
        if (!connPump(&conn)) {
            fail("Connection lost");
            break;
        }
        
        char line[TC_LINE_MAX];
        while (conn.fd >= 0 && connReadLine(&conn, line, sizeof(line))) {
            if (g_cipher.active) {
                char plain[TC_LINE_MAX];
                if (!tcDecryptLine(&g_cipher, line, plain, sizeof(plain))) {
                    fail("Encrypted frame rejected");
                    break;
                }
                handleLine(plain);
            } else {
                handleLine(line);
            }
        }
        if (conn.fd < 0) break;

        now = osGetTime();
        if (now > lastReceived && now - lastReceived > LINK_TIMEOUT_MS) {
            fail("Computer stopped responding");
            break;
        }
        if (state == STATE_CONNECTED) {
            if (syncReadFile && conn.outLen < 512) {
                char chunk[161];
                size_t n = fread(chunk, 1, 160, syncReadFile);
                if (n > 0) {
                    chunk[n] = '\0';
                    tcSend(&conn, "PLOAD_CHUNK %s", chunk);
                } else {
                    fclose(syncReadFile);
                    syncReadFile = NULL;
                    tcSend(&conn, "PLOAD_END");
                }
            }
            sendInput(down, held, (down & KEY_TOUCH) != 0);
            if (state != STATE_CONNECTED) break;
            if (now - lastPing >= PING_INTERVAL_MS) {
                tcSend(&conn, "PING");
                lastPing = now;
            }
            if (now - lastStatusPoll >= STATUS_POLL_MS) {
                u8 bat = 0;
                PTMU_GetBatteryLevel(&bat);
                u8 wifi = osGetWifiStrength();
                if (bat != cachedBat || wifi != cachedWifi) {
                    cachedBat = bat;
                    cachedWifi = wifi;
                    needsRedraw = true;
                }
                lastStatusPoll = now;
            }
            if (!screenOff && !isGameView(view) && lastInputMs && now > lastInputMs && now - lastInputMs >= IDLE_SLEEP_MS) {
                screenOff = true;
                setBacklight(false);
            }
            if (!connPump(&conn)) fail("Connection lost");
        }
        break;
    }

    case STATE_ERROR:
        if (down & KEY_A) startSearching(true);
        else if (down & KEY_X) promptManualAddress();
        break;
    }
}

static void draw(void)
{
    char detail[160] = "";
    const char *title = "";
    const char *help = "START: quit";

    switch (state) {
    case STATE_SEARCHING:
        title = "Searching...";
        snprintf(detail, sizeof(detail), "Open the companion app on your computer");
        help = "X: enter IP address    START: quit";
        break;
    case STATE_CONNECTING:
    case STATE_HANDSHAKE:
        title = "Connecting...";
        snprintf(detail, sizeof(detail), "%s", targetHost);
        break;
    case STATE_CONNECTED:
        title = "Connected";
        snprintf(detail, sizeof(detail), "%s  |  %s  |  Bat %u/5  WiFi %u/3",
                pcName, profileName[0] ? profileName : "Default", cachedBat, cachedWifi);
        help = "Hold START + SELECT to quit";
        if (isGameView(view)) {
            title = modeError[0] ? "Controller unavailable" : "Controller mode";
            if (modeError[0]) snprintf(detail, sizeof(detail), "%s", modeError);
            help = "Hold START + SELECT for 2 seconds to quit";
        }
        break;
    case STATE_ERROR:
        title = "Disconnected";
        g_cipher.active = 0;
        snprintf(detail, sizeof(detail), "%s", errorMessage);
        help = "A: retry    X: enter IP address    START: quit";
        break;
    }

    if (state == STATE_SEARCHING) {
        if (discoveredCount > 0) {
            title = "Select a computer";
            snprintf(detail, sizeof(detail), "%d computer%s found on your network",
                    discoveredCount, discoveredCount == 1 ? "" : "s");
            help = "Tap or A: connect    X: manual IP    START: quit";
        }
        uiDrawPicker(title, detail, help, discovered, discoveredCount, selectedHost);
        return;
    }

    int pressed = touching && (activeHit.kind == HIT_BUTTON || activeHit.kind == HIT_KEY) ? activeHit.id : -1;
    uiDraw(title, detail, help, state == STATE_CONNECTED, view, deck, pressed);
}

int main(void)
{
    if (!uiInit()) {
        uiExit();
        return 1;
    }
    cfguInit();
    initSdTokenKey();
    ptmuInit();
    APT_CheckNew3DS(&isNew3ds);
    haveLcd = R_SUCCEEDED(gspLcdInit());
    HIDUSER_EnableAccelerometer();
    HIDUSER_EnableGyroscope();
    haveIrrst = R_SUCCEEDED(irrstInit()); /* C-Stick, New 3DS only. */
    haveNet = netInit();
    aptHook(&aptCookie, onAptHook, NULL);

    connReset(&conn);
    resetDeck();
    loadSettings();
    loadSavedHosts();
    if (haveNet) startSearching(true);
    else fail("Could not start networking");

    while (aptMainLoop()) {
        hidScanInput();
        u32 down = hidKeysDown();
        u32 held = hidKeysHeld();

        if (state == STATE_CONNECTED) {
            if ((held & KEY_START) && (held & KEY_SELECT)) {
                /* Games use these two together, so controller mode wants a long hold. */
                if (!quitHeldSince) quitHeldSince = osGetTime();
                if (!isGameView(view) || osGetTime() - quitHeldSince >= GAME_QUIT_HOLD_MS) break;
            } else {
                quitHeldSince = 0;
            }
        } else if (down & KEY_START) {
            break;
        }

        if (haveNet) update(down, held);
        if ((state == STATE_CONNECTED && screenOff) || !needsRedraw) {
            gspWaitForVBlank();
        } else {
            draw();
            needsRedraw = false;
        }
    }

    aptUnhook(&aptCookie);
    connClose(&conn);
    udpClose();
    discoveryClose(&discoveryFd);
    netExit();
    if (haveIrrst) irrstExit();
    setBacklight(true);
    if (haveLcd) gspLcdExit();
    HIDUSER_DisableGyroscope();
    HIDUSER_DisableAccelerometer();
    ptmuExit();
    cfguExit();
    uiExit();
    return 0;
}