#include "ui.h"

#include <3ds.h>
#include <citro2d.h>
#include <string.h>

#define SCREEN_W 320
#define BAR_Y 200
#define BAR_H 40
#define DECK_COLS 4
#define DECK_ROWS 3
#define CELL_W (SCREEN_W / DECK_COLS)

/* Staggered 5-row keyboard geometry (320 x 240, 48px per row) */
#define KB_ROW_H 48
#define KB_KEY_W 32

/* Special keyboard key IDs */
#define KB_ACT_MOD   40
#define KB_ACT_BKSP  41
#define KB_ACT_SYM   42
#define KB_ACT_ACC   43
#define KB_ACT_COMMA 44
#define KB_ACT_SPACE 45
#define KB_ACT_DOT   46
#define KB_ACT_ENTER 47

static C3D_RenderTarget *top;
static C3D_RenderTarget *bottom;
static C2D_TextBuf textBuf;

/* 0: lower, 1: upper, 2: sym 1/2, 3: sym 2/2, 4: accents lower, 5: accents upper */
static int kbPage = 0;
static bool shiftLocked = false;

/* 37 grid slots per page:
   0..9   = Row 0 (10 keys)
   10..19 = Row 1 (10 keys)
   20..29 = Row 2 (9 centered keys on pages 0-1, 10 keys on pages 2-5)
   30..36 = Row 3 middle (7 keys between Mod and Backspace) */
static const char *const kbPages[6][37] = {
    /* 0: ABC lowercase */
    {
        "1", "2", "3", "4", "5", "6", "7", "8", "9", "0",
        "q", "w", "e", "r", "t", "y", "u", "i", "o", "p",
        "a", "s", "d", "f", "g", "h", "j", "k", "l", NULL,
        "z", "x", "c", "v", "b", "n", "m"
    },
    /* 1: ABC uppercase */
    {
        "1", "2", "3", "4", "5", "6", "7", "8", "9", "0",
        "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P",
        "A", "S", "D", "F", "G", "H", "J", "K", "L", NULL,
        "Z", "X", "C", "V", "B", "N", "M"
    },
    /* 2: Symbols 1/2 + navigation */
    {
        "!", "@", "#", "$", "%", "^", "&", "*", "(", ")",
        "-", "_", "=", "+", "[", "]", "{", "}", "\\", "|",
        "`", "~", ";", ":", "'", "\"", "/", "?", "<", ">",
        "Tab", "Esc", "←", "→", "↑", "↓", "Del"
    },
    /* 3: Symbols 2/2 (math, typography, extra nav) */
    {
        "±", "×", "÷", "≠", "≤", "≥", "≈", "∞", "√", "π",
        "§", "¶", "•", "—", "–", "…", "«", "»", "©", "®",
        "™", "¢", "€", "£", "¥", "°", "‰", "µ", "²", "³",
        "Home", "End", "PgUp", "PgDn", "¼", "½", "¾"
    },
    /* 4: Accents lowercase */
    {
        "á", "é", "í", "ó", "ú", "ü", "ñ", "ç", "¿", "¡",
        "à", "è", "ì", "ò", "ù", "â", "ê", "î", "ô", "û",
        "ä", "ë", "ï", "ö", "ÿ", "ã", "õ", "å", "æ", "ø",
        "œ", "ß", "€", "£", "¥", "°", "±"
    },
    /* 5: Accents uppercase */
    {
        "Á", "É", "Í", "Ó", "Ú", "Ü", "Ñ", "Ç", "¿", "¡",
        "À", "È", "Ì", "Ò", "Ù", "Â", "Ê", "Î", "Ô", "Û",
        "Ä", "Ë", "Ï", "Ö", "Ÿ", "Ã", "Õ", "Å", "Æ", "Ø",
        "Œ", "ẞ", "€", "£", "¥", "°", "±"
    }
};

bool uiInit(void)
{
    gfxInitDefault();
    if (!C3D_Init(C3D_DEFAULT_CMDBUF_SIZE)) return false;
    if (!C2D_Init(C2D_DEFAULT_MAX_OBJECTS)) return false;
    C2D_Prepare();
    top = C2D_CreateScreenTarget(GFX_TOP, GFX_LEFT);
    bottom = C2D_CreateScreenTarget(GFX_BOTTOM, GFX_LEFT);
    textBuf = C2D_TextBufNew(4096);
    return top && bottom && textBuf;
}

void uiExit(void)
{
    if (textBuf) C2D_TextBufDelete(textBuf);
    C2D_Fini();
    C3D_Fini();
    gfxExit();
}

static int deckRowY(int row)
{
    return row * BAR_Y / DECK_ROWS;
}

const char *uiKeyboardPress(int keyId, bool *isSpecial)
{
    *isSpecial = false;

    if (keyId == KB_ACT_SYM) {
        kbPage = (kbPage == 2 || kbPage == 3) ? 0 : 2;
        shiftLocked = false;
        return NULL;
    }
    if (keyId == KB_ACT_ACC) {
        kbPage = (kbPage == 4 || kbPage == 5) ? 0 : 4;
        shiftLocked = false;
        return NULL;
    }
    if (keyId == KB_ACT_MOD) {
        if (kbPage == 0) {
            kbPage = 1;
            shiftLocked = false;
        } else if (kbPage == 1) {
            if (!shiftLocked) shiftLocked = true;
            else { kbPage = 0; shiftLocked = false; }
        } else if (kbPage == 2) {
            kbPage = 3;
        } else if (kbPage == 3) {
            kbPage = 2;
        } else if (kbPage == 4) {
            kbPage = 5;
        } else {
            kbPage = 4;
        }
        return NULL;
    }
    if (keyId == KB_ACT_COMMA) return ",";
    if (keyId == KB_ACT_SPACE) return " ";
    if (keyId == KB_ACT_DOT)   return ".";
    if (keyId == KB_ACT_BKSP)  { *isSpecial = true; return "backspace"; }
    if (keyId == KB_ACT_ENTER) { *isSpecial = true; return "enter"; }

    if (keyId < 0 || keyId >= 37) return NULL;

    /* Special navigation keys on Sym 1/2 */
    if (kbPage == 2 && keyId >= 30 && keyId <= 36) {
        static const char *const nav1[] = { "tab", "esc", "left", "right", "up", "down", "delete" };
        *isSpecial = true;
        return nav1[keyId - 30];
    }
    /* Special navigation keys on Sym 2/2 */
    if (kbPage == 3 && keyId >= 30 && keyId <= 33) {
        static const char *const nav2[] = { "home", "end", "pageup", "pagedown" };
        *isSpecial = true;
        return nav2[keyId - 30];
    }

    const char *ch = kbPages[kbPage][keyId];
    if (kbPage == 1 && !shiftLocked) kbPage = 0; /* One-shot Shift */
    return ch;
}

static Hit hitNavBar(int x)
{
    Hit hit = { HIT_NONE, -1 };
    if (x < 64) {
        hit.kind = HIT_SWITCH_VIEW;
        hit.id = VIEW_DECK;
    } else if (x < 128) {
        hit.kind = HIT_SWITCH_VIEW;
        hit.id = VIEW_KEYBOARD;
    } else if (x < 192) {
        hit.kind = HIT_SWITCH_VIEW;
        hit.id = VIEW_GAME;
    } else if (x < 256) {
        hit.kind = HIT_DISCONNECT;
    } else {
        hit.kind = HIT_SLEEP;
    }
    return hit;
}

Hit uiHitTest(View view, int x, int y)
{
    Hit hit = { HIT_NONE, -1 };

    if (view == VIEW_GAME) {
        if (y >= BAR_Y) return hitNavBar(x);
        if (y < 136) {
            hit.kind = HIT_BUTTON;
            hit.id = x < SCREEN_W / 2 ? VBUTTON_L3 : VBUTTON_R3;
        } else {
            hit.kind = HIT_BUTTON;
            hit.id = VBUTTON_GUIDE;
        }
        return hit;
    }

    if (view == VIEW_KEYBOARD) {
        int row = y / KB_ROW_H;
        if (row >= 4) {
            if (x < 44)       { hit.kind = HIT_KEY; hit.id = KB_ACT_SYM; }
            else if (x < 84)  { hit.kind = HIT_KEY; hit.id = KB_ACT_ACC; }
            else if (x < 110) { hit.kind = HIT_KEY; hit.id = KB_ACT_COMMA; }
            else if (x < 206) { hit.kind = HIT_KEY; hit.id = KB_ACT_SPACE; }
            else if (x < 232) { hit.kind = HIT_KEY; hit.id = KB_ACT_DOT; }
            else if (x < 276) { hit.kind = HIT_KEY; hit.id = KB_ACT_ENTER; }
            else              { hit.kind = HIT_SWITCH_VIEW; hit.id = VIEW_DECK; }
        } else if (row == 3) {
            hit.kind = HIT_KEY;
            if (x < 48)       hit.id = KB_ACT_MOD;
            else if (x >= 272) hit.id = KB_ACT_BKSP;
            else              hit.id = 30 + (x - 48) / KB_KEY_W;
        } else if (row == 2 && kbPage <= 1) {
            int col = (x - 16) / KB_KEY_W;
            if (col < 0) col = 0;
            if (col > 8) col = 8;
            hit.kind = HIT_KEY;
            hit.id = 20 + col;
        } else {
            int col = x / KB_KEY_W;
            if (col > 9) col = 9;
            hit.kind = HIT_KEY;
            hit.id = row * 10 + col;
        }
        return hit;
    }

    /* VIEW_DECK (default) */
    if (y >= BAR_Y) return hitNavBar(x);
    int row = y * DECK_ROWS / BAR_Y;
    hit.kind = HIT_BUTTON;
    hit.id = row * DECK_COLS + x / CELL_W;
    return hit;
}


#define RGB(hex) C2D_Color32(((hex) >> 16) & 0xFF, ((hex) >> 8) & 0xFF, (hex) & 0xFF, 0xFF)

typedef struct {
    unsigned int bg, bar, surface, surfaceHi, border, ink, muted;
} Theme;

static const Theme DARK_THEME = {
    .bg        = 0x11151C,
    .bar       = 0x0D1017,
    .surface   = 0x1B212C,
    .surfaceHi = 0x262F3F,
    .border    = 0x2B3445,
    .ink       = 0xF1F5F9,
    .muted     = 0x8B98AB,
};

static const Theme LIGHT_THEME = {
    .bg        = 0xE2E8F0,
    .bar       = 0xF8FAFC,
    .surface   = 0xFFFFFF,
    .surfaceHi = 0xE4F6FD,
    .border    = 0xCBD5E1,
    .ink       = 0x334155,
    .muted     = 0x64748B,
};

static const Theme *T = &DARK_THEME;

void uiSetTheme(bool dark)
{
    T = dark ? &DARK_THEME : &LIGHT_THEME;
}

#define BG_DARK     (T->bg)
#define BAR_BG      (T->bar)
#define SURFACE     (T->surface)
#define SURFACE_HI  (T->surfaceHi)
#define BORDER      (T->border)
#define INK         (T->ink)
#define MUTED       (T->muted)
#define ACCENT      0x00B4D8
#define SHIFT_BLUE  0x2563EB
#define ORANGE      0xE59019
#define GREEN       0x22B573
#define RED_DOT     0xEF4444

#define SHAPE_Z 0.4f
#define TEXT_Z  0.5f
#define ICON_Z  0.55f

static void roundRect(float x, float y, float w, float h, float r, u32 color)
{
    if (r > w / 2) r = w / 2;
    if (r > h / 2) r = h / 2;
    C2D_DrawRectSolid(x + r, y, SHAPE_Z, w - 2 * r, h, color);
    C2D_DrawRectSolid(x, y + r, SHAPE_Z, w, h - 2 * r, color);
    C2D_DrawCircleSolid(x + r, y + r, SHAPE_Z, r, color);
    C2D_DrawCircleSolid(x + w - r, y + r, SHAPE_Z, r, color);
    C2D_DrawCircleSolid(x + r, y + h - r, SHAPE_Z, r, color);
    C2D_DrawCircleSolid(x + w - r, y + h - r, SHAPE_Z, r, color);
}

static float textWidth(const char *text, float scale, C2D_Text *parsed)
{
    float width = 0, height = 0;
    C2D_TextParse(parsed, textBuf, text);
    C2D_TextOptimize(parsed);
    C2D_TextGetDimensions(parsed, scale, scale, &width, &height);
    return width;
}

static void drawText(const char *text, float cx, float y, float scale, u32 color, float maxWidth)
{
    C2D_Text t;
    float width = textWidth(text, scale, &t);
    float sx = width > maxWidth ? scale * maxWidth / width : scale;
    float shown = width > maxWidth ? maxWidth : width;
    C2D_DrawText(&t, C2D_WithColor, cx - shown / 2, y, TEXT_Z, sx, scale, color);
}

/* Flat dark tile with optional top accent bar (pass 0 for no accent bar, NULL for icon-only). */
static void drawTile(float x, float y, float w, float h, const char *label,
                     unsigned int fill, unsigned int accentBar, float textScale, bool pressed)
{
    float left = x + 2.5f, top_ = y + 2.5f, width = w - 5.0f, height = h - 5.0f;
    float r = 6.5f;

    unsigned int borderCol = pressed ? ACCENT : BORDER;
    unsigned int faceCol = pressed && fill == SURFACE ? SURFACE_HI : fill;

    roundRect(left, top_, width, height, r, RGB(borderCol));
    roundRect(left + 1, top_ + 1, width - 2, height - 2, r - 1, RGB(faceCol));

    if (accentBar && accentBar != 0xFFFFFF) {
        roundRect(left + 5, top_ + 2, width - 10, 3, 1.5f, RGB(accentBar));
    }

    if (label && label[0]) {
    unsigned int textCol;
    if (fill == SURFACE || fill == SURFACE_HI) {
        textCol = INK;
    } else {
        unsigned int r = (fill >> 16) & 0xFF;
        unsigned int g = (fill >> 8) & 0xFF;
        unsigned int b = fill & 0xFF;
        textCol = (r * 299 + g * 587 + b * 114 > 175000) ? 0x1E293B : 0xFFFFFF;
    }
    drawText(label, left + width / 2, top_ + height / 2 - textScale * 15, textScale, RGB(textCol), width - 6);
}
}

/* Vector icons for Shift, Backspace, and Enter */
static void drawShiftIcon(float cx, float cy, u32 color, bool locked)
{
    float offset = locked ? -1.5f : 0.0f;
    C2D_DrawTriangle(cx, cy - 8 + offset, color,
                     cx - 7, cy - 1 + offset, color,
                     cx + 7, cy - 1 + offset, color, TEXT_Z);
    C2D_DrawRectSolid(cx - 3, cy - 1 + offset, TEXT_Z, 6, 7, color);
    if (locked) {
        C2D_DrawRectSolid(cx - 6, cy + 7.5f, TEXT_Z, 12, 2, color);
    }
}

static void drawBkspIcon(float cx, float cy, u32 color, u32 bg)
{
    C2D_DrawTriangle(cx - 9, cy, color,
                     cx - 3, cy - 6, color,
                     cx - 3, cy + 6, color, TEXT_Z);
    C2D_DrawRectSolid(cx - 3, cy - 6, TEXT_Z, 12, 12, color);
    C2D_DrawLine(cx + 0.5f, cy - 2.5f, bg, cx + 5.5f, cy + 2.5f, bg, 2.0f, ICON_Z);
    C2D_DrawLine(cx + 5.5f, cy - 2.5f, bg, cx + 0.5f, cy + 2.5f, bg, 2.0f, ICON_Z);
}

static void drawEnterIcon(float cx, float cy, u32 color)
{
    /* Bent return arrow (↵) */
    C2D_DrawRectSolid(cx + 5, cy - 6, TEXT_Z, 2.5f, 9, color);
    C2D_DrawRectSolid(cx - 4, cy + 1, TEXT_Z, 11.5f, 2.5f, color);
    C2D_DrawTriangle(cx - 8, cy + 2.25f, color,
                     cx - 2, cy - 2.5f, color,
                     cx - 2, cy + 7.0f, color, TEXT_Z);
}

static void drawNavBar(View active)
{
    C2D_DrawRectSolid(0, BAR_Y, SHAPE_Z, SCREEN_W, BAR_H, RGB(BAR_BG));
    C2D_DrawRectSolid(0, BAR_Y, SHAPE_Z, SCREEN_W, 1, RGB(BORDER));

    drawTile(0,   BAR_Y, 64, BAR_H, "Deck",   active == VIEW_DECK ? ACCENT : SURFACE, 0, 0.45f, false);
    drawTile(64,  BAR_Y, 64, BAR_H, "Keys",   active == VIEW_KEYBOARD ? ACCENT : SURFACE, 0, 0.45f, false);
    drawTile(128, BAR_Y, 64, BAR_H, "Pad",    active == VIEW_GAME ? ACCENT : SURFACE, 0, 0.45f, false);
    drawTile(192, BAR_Y, 64, BAR_H, "Switch", SURFACE, 0, 0.45f, false);
    drawTile(256, BAR_Y, 64, BAR_H, "Sleep",  SURFACE, 0, 0.45f, false);
    C2D_DrawCircleSolid(311, BAR_Y + 9, SHAPE_Z, 2.5f, RGB(RED_DOT));
}

static void drawDeck(const DeckButton *deck, int pressedId)
{
    for (int i = 0; i < DECK_BUTTONS; i++) {
        int row = i / DECK_COLS, col = i % DECK_COLS;
        unsigned int fill = (deck[i].rgb && deck[i].rgb != 0xFFFFFF) ? deck[i].rgb : SURFACE;
        drawTile(col * CELL_W, deckRowY(row), CELL_W, deckRowY(row + 1) - deckRowY(row),
                 deck[i].label, fill, 0, 0.48f, pressedId == i);
    }
    drawNavBar(VIEW_DECK);
}

static void drawGame(int pressedId)
{
    drawTile(3,   3, 154, 130, "L3",    SURFACE, 0, 0.8f,  pressedId == VBUTTON_L3);
    drawTile(163, 3, 154, 130, "R3",    SURFACE, 0, 0.8f,  pressedId == VBUTTON_R3);
    drawTile(3, 136, 314,  60, "Guide", ACCENT,  0, 0.65f, pressedId == VBUTTON_GUIDE);
    drawNavBar(VIEW_GAME);
}

static void drawKeyboard(int pressedId)
{
    /* Row 0 & Row 1 (10 keys each) */
    for (int row = 0; row < 2; row++) {
        for (int col = 0; col < 10; col++) {
            int id = row * 10 + col;
            drawTile(col * KB_KEY_W, row * KB_ROW_H, KB_KEY_W, KB_ROW_H,
                     kbPages[kbPage][id], SURFACE, 0, 0.54f, pressedId == id);
        }
    }

    /* Row 2 (9 centered keys on ABC, 10 keys on Sym/Accents) */
    int r2Count = (kbPage <= 1) ? 9 : 10;
    float r2Offset = (kbPage <= 1) ? 16.0f : 0.0f;
    for (int col = 0; col < r2Count; col++) {
        int id = 20 + col;
        drawTile(r2Offset + col * KB_KEY_W, 2 * KB_ROW_H, KB_KEY_W, KB_ROW_H,
                 kbPages[kbPage][id], SURFACE, 0, 0.54f, pressedId == id);
    }

    /* Row 3: Left Mod key (48px) */
    float r3y = 3 * KB_ROW_H;
    if (kbPage == 2 || kbPage == 3) {
        drawTile(0, r3y, 48, KB_ROW_H, kbPage == 2 ? "1/2" : "2/2",
                 SHIFT_BLUE, 0, 0.48f, pressedId == KB_ACT_MOD);
    } else {
        unsigned int modCol = SURFACE_HI;
        if (kbPage == 1) modCol = shiftLocked ? ACCENT : SHIFT_BLUE;
        else if (kbPage == 5) modCol = SHIFT_BLUE;
        drawTile(0, r3y, 48, KB_ROW_H, NULL, modCol, 0, 0.5f, pressedId == KB_ACT_MOD);
        drawShiftIcon(24, r3y + KB_ROW_H / 2, RGB(modCol == SURFACE_HI ? INK : 0xFFFFFF), kbPage == 1 && shiftLocked);
    }

    /* Row 3: Middle 7 keys */
    for (int col = 0; col < 7; col++) {
        int id = 30 + col;
        bool isNav = (kbPage == 2) || (kbPage == 3 && col < 4);
        drawTile(48 + col * KB_KEY_W, r3y, KB_KEY_W, KB_ROW_H,
                 kbPages[kbPage][id], isNav ? SURFACE_HI : SURFACE, 0,
                 isNav ? 0.42f : 0.54f, pressedId == id);
    }

    /* Row 3: Right Backspace icon key (48px) */
    drawTile(272, r3y, 48, KB_ROW_H, NULL, ORANGE, 0, 0.5f, pressedId == KB_ACT_BKSP);
    drawBkspIcon(296, r3y + KB_ROW_H / 2, RGB(0xFFFFFF), RGB(ORANGE));

    /* Row 4: Bottom action bar */
    float r4y = 4 * KB_ROW_H;
    bool symActive = (kbPage == 2 || kbPage == 3);
    bool accActive = (kbPage == 4 || kbPage == 5);
    drawTile(0,   r4y, 44, KB_ROW_H, "Sym",   symActive ? ACCENT : SURFACE, 0, 0.46f, pressedId == KB_ACT_SYM);
    drawTile(44,  r4y, 40, KB_ROW_H, "ÁÑ",    accActive ? ACCENT : SURFACE, 0, 0.46f, pressedId == KB_ACT_ACC);
    drawTile(84,  r4y, 26, KB_ROW_H, ",",     SURFACE,                      0, 0.54f, pressedId == KB_ACT_COMMA);
    drawTile(110, r4y, 96, KB_ROW_H, "Space", SURFACE,                      0, 0.46f, pressedId == KB_ACT_SPACE);
    drawTile(206, r4y, 26, KB_ROW_H, ".",     SURFACE,                      0, 0.54f, pressedId == KB_ACT_DOT);
    drawTile(232, r4y, 44, KB_ROW_H, NULL,    GREEN,                        0, 0.5f,  pressedId == KB_ACT_ENTER);
    drawEnterIcon(254, r4y + KB_ROW_H / 2, RGB(0xFFFFFF));
    drawTile(276, r4y, 44, KB_ROW_H, "Deck",  SURFACE_HI,                   0, 0.44f, false);
}

static void drawBottom(View view, const DeckButton *deck, int pressedId)
{
    if (view == VIEW_GAME) drawGame(pressedId);
    else if (view == VIEW_KEYBOARD) drawKeyboard(pressedId);
    else drawDeck(deck, pressedId);
}

static void drawTop(const char *title, const char *detail, const char *help, bool connected)
{
    C2D_DrawRectSolid(0, 0, SHAPE_Z, 400, 240, RGB(BG_DARK));

    C2D_DrawRectSolid(0, 0, SHAPE_Z, 400, 44, RGB(BAR_BG));
    C2D_DrawRectSolid(0, 44, SHAPE_Z, 400, 2, RGB(ACCENT));
    drawText("3DS TouchCentre", 200, 10, 0.8f, RGB(INK), 380);

    roundRect(24, 66, 352, 106, 14, RGB(BORDER));
    roundRect(25, 67, 350, 104, 13, RGB(SURFACE));

    C2D_Text measured;
    float width = textWidth(title, 0.75f, &measured);
    if (width > 290) width = 290;
    unsigned int light = connected ? GREEN : ORANGE;
    C2D_DrawCircleSolid(200 - width / 2 - 16, 100, SHAPE_Z, 6, RGB(light));
    drawText(title, 200 + 4, 88, 0.75f, RGB(INK), 290);
    drawText(detail, 200, 130, 0.52f, RGB(MUTED), 330);

    roundRect(12, 194, 376, 30, 12, RGB(BORDER));
    roundRect(13, 195, 374, 28, 11, RGB(SURFACE));
    drawText(help, 200, 201, 0.47f, RGB(MUTED), 356);
}

void uiDraw(const char *title, const char *detail, const char *help,
            bool connected, View view, const DeckButton *deck, int pressedId)
{
    C3D_FrameBegin(C3D_FRAME_SYNCDRAW);
    C2D_TextBufClear(textBuf);

    C2D_TargetClear(top, RGB(BG_DARK));
    C2D_SceneBegin(top);
    drawTop(title, detail, help, connected);

    C2D_TargetClear(bottom, RGB(BG_DARK));
    C2D_SceneBegin(bottom);
    C2D_DrawRectSolid(0, 0, SHAPE_Z, SCREEN_W, 240, RGB(BG_DARK));
    if (connected) {
        drawBottom(view, deck, pressedId);
    } else {
        roundRect(40, 86, 240, 66, 14, RGB(BORDER));
        roundRect(41, 87, 238, 64, 13, RGB(SURFACE));
        drawText("Not connected", 160, 110, 0.6f, RGB(MUTED), 220);
    }

    C3D_FrameEnd(0);
}

int uiHitTestPicker(int x, int y, int hostCount)
{
    (void)x;
    if (y >= 200) return -2; /* Manual IP button */
    if (y < 26) return -1;
    int idx = (y - 26) / 42;
    return (idx >= 0 && idx < hostCount) ? idx : -1;
}

void uiDrawPicker(const char *title, const char *detail, const char *help,
                  const DiscoveredHost *hosts, int hostCount, int selected)
{
    C3D_FrameBegin(C3D_FRAME_SYNCDRAW);
    C2D_TextBufClear(textBuf);

    C2D_TargetClear(top, RGB(BG_DARK));
    C2D_SceneBegin(top);
    drawTop(title, detail, help, false);

    C2D_TargetClear(bottom, RGB(BG_DARK));
    C2D_SceneBegin(bottom);
    C2D_DrawRectSolid(0, 0, SHAPE_Z, SCREEN_W, 240, RGB(BG_DARK));

    drawText("DISCOVERED COMPUTERS", 160, 6, 0.44f, RGB(MUTED), 300);

    if (hostCount == 0) {
        roundRect(24, 72, 272, 64, 12, RGB(BORDER));
        roundRect(25, 73, 270, 62, 11, RGB(SURFACE));
        drawText("Searching local network...", 160, 96, 0.52f, RGB(MUTED), 250);
    } else {
        for (int i = 0; i < hostCount && i < MAX_HOSTS; i++) {
            float y = 26 + i * 42;
            bool sel = (i == selected);
            roundRect(10, y, 300, 38, 8, RGB(sel ? ACCENT : BORDER));
            roundRect(11, y + 1, 298, 36, 7, RGB(sel ? SURFACE_HI : SURFACE));

            drawText(hosts[i].name, 130, y + 4, 0.50f, RGB(INK), 210);
            drawText(hosts[i].host, 130, y + 21, 0.38f, RGB(MUTED), 210);

            if (hosts[i].paired) {
                roundRect(248, y + 10, 54, 18, 9, RGB(GREEN));
                drawText("Paired", 275, y + 12, 0.38f, RGB(0xFFFFFF), 48);
            }
        }
    }

    drawTile(8, 200, 304, 36, "Enter IP address manually (X)", SURFACE, 0, 0.46f, false);
    C3D_FrameEnd(0);
}