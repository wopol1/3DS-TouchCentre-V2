#pragma once

#include <stdbool.h>

#define DECK_BUTTONS 12
#define LABEL_MAX 64

/* Controller screen buttons, ids in the order the computer expects. */
#define VBUTTON_L3    204
#define VBUTTON_R3    205
#define VBUTTON_GUIDE 206
#define MAX_HOSTS 4

typedef struct {
    char name[64];
    char host[64];
    int port;
    bool paired;
} DiscoveredHost;

typedef struct {
    char label[LABEL_MAX];
    unsigned int rgb;
} DeckButton;

typedef enum { VIEW_DECK, VIEW_KEYBOARD, VIEW_GAME } View;

typedef enum {
    HIT_NONE,
    HIT_BUTTON,      /* id holds the on-screen button */
    HIT_SWITCH_VIEW, /* id holds the View to switch to */
    HIT_KEY,         /* id holds the live keyboard key */
    HIT_SLEEP,       /* turns off both screens until tapped */
    HIT_DISCONNECT   /* disconnects and opens the host picker */
} HitKind;

typedef struct {
    HitKind kind;
    int id;
} Hit;

bool uiInit(void);
void uiExit(void);
Hit uiHitTest(View view, int x, int y);

/* Handles a live keyboard tap. Returns text to send via "S " (or key name via "KEY " if *isSpecial is true),
   or NULL if the key only changed the keyboard page. */
const char *uiKeyboardPress(int keyId, bool *isSpecial);
void uiSetTheme(bool dark);

/* Draws both screens. When connected is false the bottom screen stays idle. */
void uiDraw(const char *title, const char *detail, const char *help,
            bool connected, View view, const DeckButton *deck, int pressedId);

int uiHitTestPicker(int x, int y, int hostCount);
void uiDrawPicker(const char *title, const char *detail, const char *help,
                  const DiscoveredHost *hosts, int hostCount, int selected);