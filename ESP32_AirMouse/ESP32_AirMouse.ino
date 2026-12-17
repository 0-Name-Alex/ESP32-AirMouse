/*
 * ESP32 + MPU-6050 BLE Air Mouse (6 Buttons + Macro Pad + Click Assist + BLE OTA)
 *
 * Firmware v2.7
 * - Composite BLE HID (0x1812):
 *     Report ID 1: Mouse (5 buttons + X + Y + Wheel)
 *     Report ID 2: Standard Keyboard (slides & shortcuts)
 *     Report ID 3: Consumer Media Control
 *     Report ID 4: Vendor Input (10B: 3D Telemetry & OTA status)
 *     Report ID 5: Vendor Feature (20B: Read/Write NVS AirMouseConfig)
 *     Report ID 6: Vendor Output (64B: BLE OTA, Recenter & Grip-Zero commands)
 * - Direct error-checked Wire I2C for MPU-6050 (100 kHz, 0x68/0x69)
 * - Arbitrary 3D glued-sensor orientation calibration ("Set Current Grip = Zero")
 * - 3-axis stationarity-based auto-zero drift cancellation
 * - 6 configurable tactile switches (B1..B6)
 */

#include <Wire.h>
#include <Preferences.h>
#include <Update.h>
#include <BLEDevice.h>
#include <BLEUtils.h>
#include <BLEServer.h>
#include <BLEHIDDevice.h>
#include <BLESecurity.h>
#include <BLE2902.h>
#include "esp_sleep.h"
#include "driver/rtc_io.h"

// ---------------- Firmware Version ----------------
constexpr uint8_t FW_MAJOR = 2;
constexpr uint8_t FW_MINOR = 7;
constexpr gpio_num_t WAKE_BTN_GPIO = GPIO_NUM_25;  // B4 (RTC GPIO) wakes from deep sleep

// ---------------- Pin Mapping ----------------
constexpr int I2C_SDA_PIN = 21;
constexpr int I2C_SCL_PIN = 22;
uint8_t mpuI2cAddr = 0x68;

constexpr int NUM_BUTTONS = 6;
constexpr int BTN_PINS[NUM_BUTTONS] = {
  13,  // B1 (Left Click - Top)
  19,  // B2 (Right Click)
  27,  // B3 (Clutch / Pause)
  25,  // B4 (DPI Cycle - Also Deep Sleep Wakeup)
  23,  // B5 (Back)
  18   // B6 (Forward - Bottom)
};
const char *BTN_NAMES[NUM_BUTTONS] = {
  "B1_LEFT", "B2_RIGHT", "B3_CLUTCH", "B4_DPI", "B5_BACK", "B6_FORWARD"
};

// ---------------- Tuning & Constants ----------------
constexpr int AUTO_ZERO_STILL_SAMPLES = 35;
constexpr uint32_t REPORT_INTERVAL_MS = 10;   // 100 Hz
constexpr uint32_t DEBOUNCE_MS = 15;
constexpr int CALIBRATION_SAMPLES = 100;

// MPU-6050 Registers
constexpr uint8_t REG_SMPLRT_DIV = 0x19;
constexpr uint8_t REG_CONFIG     = 0x1A;
constexpr uint8_t REG_GYRO_CFG   = 0x1B;
constexpr uint8_t REG_ACCEL_CFG  = 0x1C;
constexpr uint8_t REG_ACCEL_XOUT = 0x3B;
constexpr uint8_t REG_PWR_MGMT_1 = 0x6B;
constexpr uint8_t REG_WHO_AM_I   = 0x75;
constexpr float ACCEL_LSB_PER_G  = 8192.0f;   // ±4g
constexpr float GYRO_LSB_PER_DPS = 65.5f;     // ±500 deg/s

// ---------------- Action IDs (Shared with Companion App) ----------------
enum SwitchAction : uint8_t {
  ACT_DISABLED      = 0,
  ACT_MOUSE_LEFT    = 1,
  ACT_MOUSE_RIGHT   = 2,
  ACT_MOUSE_MIDDLE  = 3,
  ACT_MOUSE_BACK    = 4,
  ACT_MOUSE_FORWARD = 5,
  ACT_CLUTCH        = 6,
  ACT_DPI_CYCLE     = 7,
  ACT_RECENTER_BIAS = 8,
  ACT_SCROLL_UP     = 9,
  ACT_SCROLL_DOWN   = 10,
  ACT_VOL_UP        = 11,
  ACT_VOL_DOWN      = 12,
  ACT_MUTE          = 13,
  ACT_PLAY_PAUSE    = 14,
  ACT_NEXT_TRACK    = 15,
  ACT_PREV_TRACK    = 16,
  ACT_SLIDE_NEXT    = 17,
  ACT_SLIDE_PREV    = 18,
  ACT_ALT_TAB       = 19,
  ACT_WIN_D         = 20,
  ACT_COPY          = 21,
  ACT_PASTE         = 22,
  ACT_ESC           = 23,
  ACT_SPACE         = 24,
  ACT_SET_ZERO_GRIP = 25,
  ACT_SLEEP_NOW     = 26,
  ACT_TOGGLE_MACRO  = 27,
  ACT_CUT           = 28,
  ACT_UNDO          = 29,
  ACT_REDO          = 30,
  ACT_SAVE          = 31,
  ACT_SELECT_ALL    = 32,
  ACT_ENTER         = 33,
  ACT_BACKSPACE     = 34,
  ACT_SCREENSHOT    = 35,
  ACT_WIN_TAB       = 36,
  ACT_TOGGLE_DWELL  = 37,
  ACT_DOUBLE_CLICK  = 38
};

enum ConfigFlags : uint8_t {
  FLAG_INVERT_X     = (1 << 0),
  FLAG_INVERT_Y     = (1 << 1),
  FLAG_INVERT_WHEEL = (1 << 2),
  FLAG_ACCEL        = (1 << 3),
  FLAG_ROLL_COMP    = (1 << 4),
  FLAG_MACRO_MODE   = (1 << 5),
  FLAG_MACRO_PAUSE  = (1 << 6),
  FLAG_CLICK_ASSIST = (1 << 7)
};

// Exact 20-byte packed config packet:
// actions[0..5] = B1..B6, actions[6] = mountTwist15 (0..23 -> 0..345 deg), actions[7] = sleepMinutes (0=Off), actions[8] = dwell100ms (0=Off)
struct AirMouseConfig {
  uint8_t magic;         // 0xA5
  uint8_t version;       // 2
  uint8_t sensNormal100; // 45 -> 0.45
  uint8_t sensFine100;   // 20 -> 0.20
  uint8_t sensFast100;   // 75 -> 0.75
  uint8_t activeDpiIdx;  // 0=Normal, 1=Fine, 2=Fast
  uint8_t deadzone10;    // 30 -> 3.0 deg/s
  uint8_t flags;         // ConfigFlags bitmask
  uint8_t actions[9];    // [0..5]=B1..B6, [6]=mountTwist15, [7]=sleepMinutes, [8]=reserved
  uint8_t fwMajor;       // Read-only firmware major
  uint8_t fwMinor;       // Read-only firmware minor
  uint8_t checksum;      // XOR of bytes 0..18
} __attribute__((packed));

static_assert(sizeof(AirMouseConfig) == 20, "AirMouseConfig must be 20 bytes");

// Composite BLE HID Report Map (IDs 1..6)
const uint8_t hidReportDescriptor[] = {
  // --- Report ID 1: Mouse ---
  0x05, 0x01,        // Usage Page (Generic Desktop)
  0x09, 0x02,        // Usage (Mouse)
  0xA1, 0x01,        // Collection (Application)
  0x85, 0x01,        //   Report ID (1)
  0x09, 0x01,        //   Usage (Pointer)
  0xA1, 0x00,        //   Collection (Physical)
  0x05, 0x09,        //     Usage Page (Button)
  0x19, 0x01,        //     Usage Minimum (Button 1)
  0x29, 0x05,        //     Usage Maximum (Button 5)
  0x15, 0x00,        //     Logical Minimum (0)
  0x25, 0x01,        //     Logical Maximum (1)
  0x95, 0x05,        //     Report Count (5)
  0x75, 0x01,        //     Report Size (1)
  0x81, 0x02,        //     Input (Data, Variable, Absolute)
  0x95, 0x01,        //     Report Count (1)
  0x75, 0x03,        //     Report Size (3)
  0x81, 0x03,        //     Input (Constant) - 3-bit padding
  0x05, 0x01,        //     Usage Page (Generic Desktop)
  0x09, 0x30,        //     Usage (X)
  0x09, 0x31,        //     Usage (Y)
  0x09, 0x38,        //     Usage (Wheel)
  0x15, 0x81,        //     Logical Minimum (-127)
  0x25, 0x7F,        //     Logical Maximum (127)
  0x75, 0x08,        //     Report Size (8)
  0x95, 0x03,        //     Report Count (3)
  0x81, 0x06,        //     Input (Data, Variable, Relative)
  0xC0,              //   End Collection
  0xC0,              // End Collection

  // --- Report ID 2: Keyboard ---
  0x05, 0x01,        // Usage Page (Generic Desktop)
  0x09, 0x06,        // Usage (Keyboard)
  0xA1, 0x01,        // Collection (Application)
  0x85, 0x02,        //   Report ID (2)
  0x05, 0x07,        //   Usage Page (Keyboard/Keypad)
  0x19, 0xE0,        //   Usage Minimum (Left Control)
  0x29, 0xE7,        //   Usage Maximum (Right GUI)
  0x15, 0x00,        //   Logical Minimum (0)
  0x25, 0x01,        //   Logical Maximum (1)
  0x75, 0x01,        //   Report Size (1)
  0x95, 0x08,        //   Report Count (8)
  0x81, 0x02,        //   Input (Data, Variable, Absolute) - Modifiers
  0x95, 0x01,        //   Report Count (1)
  0x75, 0x08,        //   Report Size (8)
  0x81, 0x01,        //   Input (Constant) - Reserved
  0x95, 0x06,        //   Report Count (6)
  0x75, 0x08,        //   Report Size (8)
  0x15, 0x00,        //   Logical Minimum (0)
  0x25, 0x65,        //   Logical Maximum (101)
  0x05, 0x07,        //   Usage Page (Keyboard/Keypad)
  0x19, 0x00,        //   Usage Minimum (0)
  0x29, 0x65,        //   Usage Maximum (101)
  0x81, 0x00,        //   Input (Data, Array) - 6 keys
  0xC0,              // End Collection

  // --- Report ID 3: Consumer Media Control ---
  0x05, 0x0C,        // Usage Page (Consumer)
  0x09, 0x01,        // Usage (Consumer Control)
  0xA1, 0x01,        // Collection (Application)
  0x85, 0x03,        //   Report ID (3)
  0x15, 0x00,        //   Logical Minimum (0)
  0x25, 0x01,        //   Logical Maximum (1)
  0x75, 0x01,        //   Report Size (1)
  0x95, 0x08,        //   Report Count (8)
  0x09, 0xE9,        //   Usage (Volume Increment)     - bit 0
  0x09, 0xEA,        //   Usage (Volume Decrement)     - bit 1
  0x09, 0xE2,        //   Usage (Mute)                 - bit 2
  0x09, 0xCD,        //   Usage (Play/Pause)           - bit 3
  0x09, 0xB5,        //   Usage (Scan Next Track)      - bit 4
  0x09, 0xB6,        //   Usage (Scan Previous Track)  - bit 5
  0x09, 0xB7,        //   Usage (Stop)                 - bit 6
  0x0A, 0x24, 0x02,  //   Usage (AC Back)              - bit 7
  0x81, 0x02,        //   Input (Data, Variable, Absolute)
  0xC0,              // End Collection

  // --- Report ID 4, 5, 6: Vendor-Defined Telemetry, Config & OTA ---
  0x06, 0x00, 0xFF,  // Usage Page (Vendor Defined 0xFF00)
  0x09, 0x01,        // Usage (Vendor Usage 1)
  0xA1, 0x01,        // Collection (Application)
  0x85, 0x04,        //   Report ID (4): Input Telemetry / OTA Status (10 bytes)
  0x09, 0x02,        //   Usage (Vendor Usage 2)
  0x15, 0x00,        //   Logical Minimum (0)
  0x26, 0xFF, 0x00,  //   Logical Maximum (255)
  0x75, 0x08,        //   Report Size (8)
  0x95, 0x0A,        //   Report Count (10)
  0x81, 0x02,        //   Input (Data, Variable, Absolute)
  0x85, 0x05,        //   Report ID (5): Feature Config (20 bytes)
  0x09, 0x03,        //   Usage (Vendor Usage 3)
  0x15, 0x00,        //   Logical Minimum (0)
  0x26, 0xFF, 0x00,  //   Logical Maximum (255)
  0x75, 0x08,        //   Report Size (8)
  0x95, 0x14,        //   Report Count (20)
  0xB1, 0x02,        //   Feature (Data, Variable, Absolute)
  0x85, 0x06,        //   Report ID (6): Output OTA / Commands (64 bytes)
  0x09, 0x04,        //   Usage (Vendor Usage 4)
  0x15, 0x00,        //   Logical Minimum (0)
  0x26, 0xFF, 0x00,  //   Logical Maximum (255)
  0x75, 0x08,        //   Report Size (8)
  0x95, 0x40,        //   Report Count (64)
  0x91, 0x02,        //   Output (Data, Variable, Absolute)
  0xC0               // End Collection
};

struct MouseReport {
  uint8_t buttons;
  int8_t x;
  int8_t y;
  int8_t wheel;
} __attribute__((packed));

struct KeyboardReport {
  uint8_t modifiers;
  uint8_t reserved;
  uint8_t keys[6];
} __attribute__((packed));

struct VendorInputPacket {
  uint8_t pktType;   // 0x01 = 3D Telemetry, 0x02 = OTA Status
  int16_t pitch10;   // or otaCode
  int16_t roll10;    // or otaPct
  int16_t yaw10;
  uint8_t status;    // bit0=clutch, bit1=mpuReady, bits2..3=activeDpiIdx, bit4=macroMode, bit5=dwellOn
  uint8_t btnMask;   // bits0..5=physical B1..B6 pressed (for live UI highlight)
  uint8_t fwMinor;
} __attribute__((packed));

static_assert(sizeof(VendorInputPacket) == 10, "VendorInputPacket must be 10 bytes");

struct DebouncedButton {
  int pin;
  const char *name;
  bool stablePressed;
  bool lastRawPressed;
  uint32_t lastChangeMs;
  uint32_t lastStableMs;
};

struct Vec3 {
  float x, y, z;
};

DebouncedButton btnState[NUM_BUTTONS];
Preferences prefs;
AirMouseConfig cfg;
uint8_t macroActions[NUM_BUTTONS] = {
  ACT_COPY, ACT_PASTE, ACT_UNDO, ACT_SAVE, ACT_PLAY_PAUSE, ACT_SCREENSHOT
};

BLEHIDDevice *hid = nullptr;
BLECharacteristic *inputMouse = nullptr;
BLECharacteristic *inputKeyboard = nullptr;
BLECharacteristic *inputConsumer = nullptr;
BLECharacteristic *inputVendor = nullptr;
BLECharacteristic *featureConfig = nullptr;
BLECharacteristic *outputVendor = nullptr;

volatile bool deviceConnected = false;
volatile bool restartAdvPending = false;
uint32_t disconnectMs = 0;

bool mpuReady = false;
volatile bool recalibrateRequested = false;
volatile bool captureZeroGripRequested = false;
volatile bool calibrateFwdRequested = false;
volatile bool sleepRequested = false;
volatile bool macroSyncRequested = false;
uint32_t lastActivityMs = 0;

// 3D Sensor-to-Hand Orthonormal Basis (stored mountUp & mountFwd in NVS)
float mountUp[3] = {0.0f, 0.0f, 1.0f};
float mountFwd[3] = {0.0f, 1.0f, 0.0f};
bool hasMountFwd = false;
Vec3 basisUp    = {0.0f, 0.0f, 1.0f};
Vec3 basisFwd   = {0.0f, 1.0f, 0.0f};
Vec3 basisRight = {1.0f, 0.0f, 0.0f};
Vec3 gravVec    = {0.0f, 0.0f, 1.0f};
Vec3 lastWorldRight = {1.0f, 0.0f, 0.0f};

// BLE OTA state
bool otaActive = false;
uint32_t otaExpectedSize = 0;
uint32_t otaWritten = 0;
int otaLastPct = -1;
volatile bool rebootPending = false;
uint32_t rebootRequestMs = 0;

uint8_t lastSentButtons = 0;
float gyroBias[3] = {0.0f, 0.0f, 0.0f};
float rollAngleRad = 0.0f;
float pitchDeg = 0.0f;
float yawDeg = 0.0f;
float remX = 0.0f;
float remY = 0.0f;
int i2cErrorStreak = 0;

// ---------------- 3D Vector & Mount Basis Helpers ----------------
static inline float dot3(const Vec3 &a, const Vec3 &b) {
  return a.x * b.x + a.y * b.y + a.z * b.z;
}

static inline Vec3 cross3(const Vec3 &a, const Vec3 &b) {
  return {
    a.y * b.z - a.z * b.y,
    a.z * b.x - a.x * b.z,
    a.x * b.y - a.y * b.x
  };
}

static inline Vec3 norm3(Vec3 v) {
  float m = sqrtf(dot3(v, v));
  if (m < 1e-6f) return {0.0f, 0.0f, 1.0f};
  return {v.x / m, v.y / m, v.z / m};
}

void rebuildMountBasis() {
  basisUp = norm3({mountUp[0], mountUp[1], mountUp[2]});

  Vec3 fBase;
  if (hasMountFwd) {
    Vec3 rawF = norm3({mountFwd[0], mountFwd[1], mountFwd[2]});
    float p = dot3(rawF, basisUp);
    Vec3 orthoF = {rawF.x - p * basisUp.x, rawF.y - p * basisUp.y, rawF.z - p * basisUp.z};
    if (dot3(orthoF, orthoF) > 0.04f) {
      fBase = norm3(orthoF);
    } else {
      Vec3 ref = (fabsf(basisUp.y) < 0.85f) ? Vec3{0.0f, 1.0f, 0.0f} : Vec3{0.0f, 0.0f, 1.0f};
      float proj = dot3(ref, basisUp);
      fBase = norm3({ref.x - proj * basisUp.x, ref.y - proj * basisUp.y, ref.z - proj * basisUp.z});
    }
  } else {
    Vec3 ref = (fabsf(basisUp.y) < 0.85f) ? Vec3{0.0f, 1.0f, 0.0f} : Vec3{0.0f, 0.0f, 1.0f};
    float proj = dot3(ref, basisUp);
    fBase = norm3({ref.x - proj * basisUp.x, ref.y - proj * basisUp.y, ref.z - proj * basisUp.z});
  }
  Vec3 rBase = norm3(cross3(fBase, basisUp));

  uint8_t twistSteps = cfg.actions[6];
  if (twistSteps > 23) twistSteps = 0;
  float twistRad = (float)(twistSteps * 15) * 0.0174532925f;
  float c = cosf(twistRad);
  float s = sinf(twistRad);

  basisFwd = {
    c * fBase.x + s * rBase.x,
    c * fBase.y + s * rBase.y,
    c * fBase.z + s * rBase.z
  };
  basisRight = {
    -s * fBase.x + c * rBase.x,
    -s * fBase.y + c * rBase.y,
    -s * fBase.z + c * rBase.z
  };
  lastWorldRight = basisRight;
}

// ---------------- Config Helpers ----------------
uint8_t calcConfigChecksum(const AirMouseConfig &c) {
  const uint8_t *raw = (const uint8_t *)&c;
  uint8_t x = 0;
  for (size_t i = 0; i < sizeof(AirMouseConfig) - 1; i++) {
    x ^= raw[i];
  }
  return x;
}

void setDefaultConfig(AirMouseConfig &c) {
  c.magic = 0xA5;
  c.version = 2;
  c.sensNormal100 = 45;
  c.sensFine100 = 20;
  c.sensFast100 = 75;
  c.activeDpiIdx = 0;
  c.deadzone10 = 30;
  c.flags = FLAG_ACCEL | FLAG_ROLL_COMP | FLAG_MACRO_PAUSE | FLAG_CLICK_ASSIST;
  c.actions[0] = ACT_MOUSE_LEFT;
  c.actions[1] = ACT_MOUSE_RIGHT;
  c.actions[2] = ACT_CLUTCH;
  c.actions[3] = ACT_DPI_CYCLE;
  c.actions[4] = ACT_MOUSE_BACK;
  c.actions[5] = ACT_MOUSE_FORWARD;
  c.actions[6] = 0;  // mountTwist15 (0..23 -> 0..345 deg)
  c.actions[7] = 3;  // sleepMinutes (default 3 min inactivity -> deep sleep, 0=Off)
  c.actions[8] = 0;
  c.fwMajor = FW_MAJOR;
  c.fwMinor = FW_MINOR;
  c.checksum = calcConfigChecksum(c);
}

void loadConfigFromNVS() {
  prefs.begin("airmouse", false);
  size_t len = prefs.getBytesLength("cfg");
  AirMouseConfig loaded;
  if (len == sizeof(AirMouseConfig) &&
      prefs.getBytes("cfg", &loaded, sizeof(loaded)) == sizeof(loaded) &&
      loaded.magic == 0xA5 &&
      loaded.version == 2 &&
      loaded.checksum == calcConfigChecksum(loaded)) {
    cfg = loaded;
    if (cfg.actions[6] > 23) cfg.actions[6] = 0;
    if (cfg.fwMajor < 2 || (cfg.fwMajor == 2 && cfg.fwMinor < 4)) {
      cfg.flags |= FLAG_MACRO_PAUSE;
      cfg.flags &= ~FLAG_MACRO_MODE;
    }
    if (cfg.fwMajor < 2 || (cfg.fwMajor == 2 && cfg.fwMinor < 6)) {
      cfg.flags |= (FLAG_ACCEL | FLAG_ROLL_COMP | FLAG_CLICK_ASSIST);
      if (cfg.actions[8] > 25) cfg.actions[8] = 0;
    }
    cfg.fwMajor = FW_MAJOR;
    cfg.fwMinor = FW_MINOR;
    cfg.checksum = calcConfigChecksum(cfg);
    if (loaded.fwMajor != FW_MAJOR || loaded.fwMinor != FW_MINOR) {
      prefs.putBytes("cfg", &cfg, sizeof(cfg));
    }
    Serial.println("Loaded AirMouse config from NVS");
  } else {
    setDefaultConfig(cfg);
    prefs.putBytes("cfg", &cfg, sizeof(cfg));
    Serial.println("Initialized default AirMouse config in NVS");
  }

  if (prefs.getBytesLength("macros") == sizeof(macroActions)) {
    prefs.getBytes("macros", macroActions, sizeof(macroActions));
    Serial.println("Loaded Macro Pad mappings from NVS");
  } else {
    prefs.putBytes("macros", macroActions, sizeof(macroActions));
    Serial.println("Initialized default Macro Pad mappings in NVS");
  }

  if (prefs.getBytesLength("up") == sizeof(mountUp)) {
    float savedUp[3];
    if (prefs.getBytes("up", savedUp, sizeof(savedUp)) == sizeof(savedUp)) {
      float m = sqrtf(savedUp[0]*savedUp[0] + savedUp[1]*savedUp[1] + savedUp[2]*savedUp[2]);
      if (m > 0.5f && m < 1.5f) {
        mountUp[0] = savedUp[0] / m;
        mountUp[1] = savedUp[1] / m;
        mountUp[2] = savedUp[2] / m;
        Serial.printf("Loaded Grip-Zero mountUp=(%.3f, %.3f, %.3f)\n", mountUp[0], mountUp[1], mountUp[2]);
      }
    }
  }
  if (prefs.getBytesLength("fwd") == sizeof(mountFwd)) {
    float savedFwd[3];
    if (prefs.getBytes("fwd", savedFwd, sizeof(savedFwd)) == sizeof(savedFwd)) {
      float m = sqrtf(savedFwd[0]*savedFwd[0] + savedFwd[1]*savedFwd[1] + savedFwd[2]*savedFwd[2]);
      if (m > 0.5f && m < 1.5f) {
        mountFwd[0] = savedFwd[0] / m;
        mountFwd[1] = savedFwd[1] / m;
        mountFwd[2] = savedFwd[2] / m;
        hasMountFwd = true;
        Serial.printf("Loaded Forward axis mountFwd=(%.3f, %.3f, %.3f)\n", mountFwd[0], mountFwd[1], mountFwd[2]);
      }
    }
  }
  prefs.end();
  rebuildMountBasis();
  gravVec = basisUp;
}

void saveConfigToNVS() {
  cfg.magic = 0xA5;
  cfg.version = 2;
  if (cfg.actions[6] > 23) cfg.actions[6] = 0;
  cfg.fwMajor = FW_MAJOR;
  cfg.fwMinor = FW_MINOR;
  cfg.checksum = calcConfigChecksum(cfg);
  prefs.begin("airmouse", false);
  prefs.putBytes("cfg", &cfg, sizeof(cfg));
  prefs.end();
  rebuildMountBasis();
  if (featureConfig) {
    featureConfig->setValue((uint8_t *)&cfg, sizeof(cfg));
  }
}

void saveMountUpToNVS() {
  prefs.begin("airmouse", false);
  prefs.putBytes("up", mountUp, sizeof(mountUp));
  prefs.end();
  rebuildMountBasis();
}

void saveMountFwdToNVS() {
  prefs.begin("airmouse", false);
  prefs.putBytes("fwd", mountFwd, sizeof(mountFwd));
  prefs.end();
  rebuildMountBasis();
}

void sendCalStatusPacket(uint8_t code) {
  if (!inputVendor || !deviceConnected) return;
  VendorInputPacket pkt = {};
  pkt.pktType = 0x04;
  pkt.pitch10 = (int16_t)code;
  pkt.fwMinor = FW_MINOR;
  inputVendor->setValue((uint8_t *)&pkt, sizeof(pkt));
  inputVendor->notify();
}

bool calibrateForwardAxisByUpTilt() {
  if (!mpuReady) return false;
  sendCalStatusPacket(1); // Tell app: "Tilt nose UP once now!"

  Vec3 strokeDir = {0.0f, 0.0f, 0.0f};
  Vec3 sumRight  = {0.0f, 0.0f, 0.0f};
  bool startedStroke = false;
  int sampleCount = 0;
  uint32_t startMs = millis();

  while (millis() - startMs < 3500) {
    float ax, ay, az, gx, gy, gz;
    if (readImu6(ax, ay, az, gx, gy, gz)) {
      Vec3 gyrS = {gx - gyroBias[0], gy - gyroBias[1], gz - gyroBias[2]};
      float par = dot3(gyrS, basisUp);
      Vec3 wPlane = {gyrS.x - par * basisUp.x, gyrS.y - par * basisUp.y, gyrS.z - par * basisUp.z};
      float mag = sqrtf(dot3(wPlane, wPlane));

      if (!startedStroke) {
        if (mag >= 22.0f) {
          startedStroke = true;
          strokeDir = norm3(wPlane);
          sumRight = {wPlane.x, wPlane.y, wPlane.z};
          sampleCount = 1;
        }
      } else {
        if (mag < 10.0f && sampleCount >= 6) break;
        if (dot3(wPlane, strokeDir) > 0.0f && mag >= 10.0f) {
          sumRight.x += wPlane.x;
          sumRight.y += wPlane.y;
          sumRight.z += wPlane.z;
          sampleCount++;
        }
      }
    }
    delay(10);
  }

  if (!startedStroke || sampleCount < 5 || dot3(sumRight, sumRight) < 1.0f) {
    sendCalStatusPacket(3); // Failed / timeout
    Serial.println("Forward-axis tilt calibration timed out");
    return false;
  }

  Vec3 rightDir = norm3(sumRight);
  Vec3 fwdDir = norm3(cross3(basisUp, rightDir));
  mountFwd[0] = fwdDir.x;
  mountFwd[1] = fwdDir.y;
  mountFwd[2] = fwdDir.z;
  hasMountFwd = true;
  cfg.actions[6] = 0; // Reset manual 15-deg twist since exact 3D forward vector is saved
  saveMountFwdToNVS();
  saveConfigToNVS();
  rollAngleRad = 0.0f;
  pitchDeg = 0.0f;
  yawDeg = 0.0f;
  gravVec = basisUp;
  sendCalStatusPacket(2); // Success
  Serial.printf("Calibrated Forward Axis mountFwd=(%.3f, %.3f, %.3f)\n", mountFwd[0], mountFwd[1], mountFwd[2]);
  return true;
}

void saveMacrosToNVS() {
  prefs.begin("airmouse", false);
  prefs.putBytes("macros", macroActions, sizeof(macroActions));
  prefs.end();
}

void sendMacroConfigPacket() {
  if (!inputVendor || !deviceConnected) return;
  VendorInputPacket pkt = {};
  pkt.pktType = 0x03;  // Macro Pad mappings packet
  int16_t *words = &pkt.pitch10;
  uint8_t *raw = (uint8_t *)words;
  for (int i = 0; i < NUM_BUTTONS; i++) {
    raw[i] = macroActions[i];
  }
  pkt.status = (cfg.flags & FLAG_MACRO_MODE) ? 1 : 0;
  pkt.btnMask = 0;
  pkt.fwMinor = FW_MINOR;
  inputVendor->setValue((uint8_t *)&pkt, sizeof(pkt));
  inputVendor->notify();
}

float getActiveSensitivity() {
  uint8_t s100 = cfg.sensNormal100;
  if (cfg.activeDpiIdx == 1) s100 = cfg.sensFine100;
  else if (cfg.activeDpiIdx == 2) s100 = cfg.sensFast100;
  if (s100 < 5) s100 = 5;
  return (float)s100 / 100.0f;
}

void sendOtaStatus(uint8_t code, uint8_t pct) {
  if (!inputVendor || !deviceConnected) return;
  VendorInputPacket pkt = {};
  pkt.pktType = 0x02;
  pkt.pitch10 = (int16_t)code;
  pkt.roll10 = (int16_t)pct;
  inputVendor->setValue((uint8_t *)&pkt, sizeof(pkt));
  inputVendor->notify();
}

// ---------------- BLE Callbacks ----------------
class MouseServerCallbacks : public BLEServerCallbacks {
  void onConnect(BLEServer *pServer) override {
    deviceConnected = true;
    restartAdvPending = false;
    remX = 0.0f;
    remY = 0.0f;
    lastSentButtons = 0;
    Serial.println("BLE client connected");
  }

  void onDisconnect(BLEServer *pServer) override {
    deviceConnected = false;
    lastSentButtons = 0;
    if (otaActive) {
      Update.abort();
      otaActive = false;
      Serial.println("OTA aborted due to BLE disconnect");
    }
    restartAdvPending = true;
    disconnectMs = millis();
    Serial.println("BLE client disconnected - scheduling advertising restart");
  }
};

class MouseSecurityCallbacks : public BLESecurityCallbacks {
  bool onSecurityRequest() override { return true; }

#if defined(CONFIG_BLUEDROID_ENABLED)
  void onAuthenticationComplete(esp_ble_auth_cmpl_t auth_cmpl) override {
    Serial.println(auth_cmpl.success ? "BLE pairing successful" : "BLE pairing failed");
  }
#elif defined(CONFIG_NIMBLE_ENABLED)
  void onAuthenticationComplete(ble_gap_conn_desc *desc) override {
    Serial.println(desc->sec_state.encrypted ? "BLE pairing successful" : "BLE pairing failed");
  }
#endif

  uint32_t onPassKeyRequest() override { return 0; }
  void onPassKeyNotify(uint32_t pass_key) override {}
  bool onConfirmPIN(uint32_t pass_key) override { return true; }
};

class FeatureConfigCallbacks : public BLECharacteristicCallbacks {
  void onRead(BLECharacteristic *pChar) override {
    pChar->setValue((uint8_t *)&cfg, sizeof(cfg));
  }

  void onWrite(BLECharacteristic *pChar) override {
    String val = pChar->getValue();
    if (val.length() != sizeof(AirMouseConfig)) {
      Serial.printf("Feature config write rejected: length=%u\n", (unsigned)val.length());
      return;
    }
    AirMouseConfig incoming;
    memcpy(&incoming, val.c_str(), sizeof(incoming));
    if (incoming.magic != 0xA5 || incoming.version != 2 || incoming.checksum != calcConfigChecksum(incoming)) {
      Serial.println("Feature config write rejected: invalid magic/checksum");
      return;
    }
    if (incoming.activeDpiIdx > 2) incoming.activeDpiIdx = 0;
    cfg = incoming;
    saveConfigToNVS();
    Serial.printf("Config updated via HID Feature (DPI=%u sens=%.2f dz=%.1f twist=%u deg)\n",
                  cfg.activeDpiIdx, getActiveSensitivity(), cfg.deadzone10 / 10.0f, cfg.actions[6] * 15);
  }
};

class VendorOutputCallbacks : public BLECharacteristicCallbacks {
  void onWrite(BLECharacteristic *pChar) override {
    String val = pChar->getValue();
    size_t len = val.length();
    if (len < 2) return;

    const uint8_t *data = (const uint8_t *)val.c_str();
    uint8_t cmd = data[0];
    uint8_t payloadLen = data[1];

    if (cmd == 0x01 && len >= 6) {
      uint32_t totalSize = (uint32_t)data[2] |
                           ((uint32_t)data[3] << 8) |
                           ((uint32_t)data[4] << 16) |
                           ((uint32_t)data[5] << 24);
      if (otaActive) Update.abort();
      if (Update.begin(totalSize, U_FLASH)) {
        otaActive = true;
        otaExpectedSize = totalSize;
        otaWritten = 0;
        otaLastPct = 0;
        Serial.printf("HID BLE OTA started (%lu bytes)\n", (unsigned long)totalSize);
        sendOtaStatus(0x01, 0);
      } else {
        Serial.printf("HID BLE OTA Update.begin failed (%lu bytes)\n", (unsigned long)totalSize);
        sendOtaStatus(0xFF, 1);
      }
    } else if (cmd == 0x02) {
      if (!otaActive || payloadLen == 0 || (size_t)(payloadLen + 2) > len) return;
      size_t written = Update.write((uint8_t *)(data + 2), payloadLen);
      if (written != payloadLen) {
        Update.abort();
        otaActive = false;
        sendOtaStatus(0xFF, 4);
        return;
      }
      otaWritten += (uint32_t)written;
      if (otaExpectedSize > 0) {
        int pct = (int)((otaWritten * 100ULL) / otaExpectedSize);
        if (pct > 100) pct = 100;
        if (pct >= otaLastPct + 5 || pct == 100) {
          otaLastPct = pct;
          sendOtaStatus(0x02, (uint8_t)pct);
        }
      }
    } else if (cmd == 0x03) {
      if (!otaActive) {
        sendOtaStatus(0xFF, 2);
        return;
      }
      if (Update.end(true)) {
        otaActive = false;
        Serial.printf("HID BLE OTA complete (%lu bytes) - rebooting\n", (unsigned long)otaWritten);
        sendOtaStatus(0x03, 100);
        rebootPending = true;
        rebootRequestMs = millis();
      } else {
        Update.abort();
        otaActive = false;
        sendOtaStatus(0xFF, 3);
      }
    } else if (cmd == 0x04) {
      if (otaActive) {
        Update.abort();
        otaActive = false;
      }
      sendOtaStatus(0x04, 0);
    } else if (cmd == 0x10) {
      recalibrateRequested = true;
    } else if (cmd == 0x11) {
      captureZeroGripRequested = true;
    } else if (cmd == 0x12) {
      sleepRequested = true;
    } else if (cmd == 0x13 && payloadLen >= 1) {
      uint8_t m = data[2];
      if (m == 0) cfg.flags &= ~FLAG_MACRO_MODE;
      else if (m == 1) cfg.flags |= FLAG_MACRO_MODE;
      else cfg.flags ^= FLAG_MACRO_MODE;
      saveConfigToNVS();
      Serial.printf("Mode switched via HID -> %s\n", (cfg.flags & FLAG_MACRO_MODE) ? "Macro Pad" : "Air Mouse");
    } else if (cmd == 0x14 && payloadLen >= NUM_BUTTONS) {
      for (int i = 0; i < NUM_BUTTONS; i++) {
        macroActions[i] = data[2 + i];
      }
      saveMacrosToNVS();
      macroSyncRequested = true;
      Serial.println("Macro Pad mappings updated via HID");
    } else if (cmd == 0x15) {
      macroSyncRequested = true;
    } else if (cmd == 0x16) {
      calibrateFwdRequested = true;
    } else if (cmd == 0x17) {
      uint8_t val = (payloadLen >= 1) ? data[2] : 255;
      if (val == 255) cfg.actions[8] = (cfg.actions[8] > 0) ? 0 : 8;
      else cfg.actions[8] = (val > 30) ? 8 : val;
      saveConfigToNVS();
      Serial.printf("Dwell Auto-Click set via HID -> %.1fs\n", cfg.actions[8] / 10.0f);
    }
  }
};

// ---------------- MPU-6050 I2C ----------------
bool writeMpuReg(uint8_t addr, uint8_t reg, uint8_t val) {
  Wire.beginTransmission(addr);
  Wire.write(reg);
  Wire.write(val);
  return Wire.endTransmission(true) == 0;
}

bool readMpuReg(uint8_t addr, uint8_t reg, uint8_t *val) {
  Wire.beginTransmission(addr);
  Wire.write(reg);
  if (Wire.endTransmission(false) != 0) return false;
  if (Wire.requestFrom((int)addr, 1, (int)true) != 1) return false;
  *val = Wire.read();
  return true;
}

bool readImu6(float &axG, float &ayG, float &azG, float &gxDps, float &gyDps, float &gzDps) {
  Wire.beginTransmission(mpuI2cAddr);
  Wire.write(REG_ACCEL_XOUT);
  if (Wire.endTransmission(false) != 0) return false;
  if (Wire.requestFrom((int)mpuI2cAddr, 14, (int)true) != 14) return false;

  uint8_t buf[14];
  for (int i = 0; i < 14; i++) {
    buf[i] = Wire.read();
  }

  int16_t rawAx = (int16_t)((buf[0] << 8) | buf[1]);
  int16_t rawAy = (int16_t)((buf[2] << 8) | buf[3]);
  int16_t rawAz = (int16_t)((buf[4] << 8) | buf[5]);
  int16_t rawGx = (int16_t)((buf[8] << 8) | buf[9]);
  int16_t rawGy = (int16_t)((buf[10] << 8) | buf[11]);
  int16_t rawGz = (int16_t)((buf[12] << 8) | buf[13]);

  axG = (float)rawAx / ACCEL_LSB_PER_G;
  ayG = (float)rawAy / ACCEL_LSB_PER_G;
  azG = (float)rawAz / ACCEL_LSB_PER_G;
  gxDps = (float)rawGx / GYRO_LSB_PER_DPS;
  gyDps = (float)rawGy / GYRO_LSB_PER_DPS;
  gzDps = (float)rawGz / GYRO_LSB_PER_DPS;
  return true;
}

bool probeMpu(uint8_t addr) {
  uint8_t who = 0;
  if (!readMpuReg(addr, REG_WHO_AM_I, &who)) return false;
  return (who == 0x68 || who == 0x69 || who == 0x70 || who == 0x71 || who == 0x72 || who == 0x73);
}

bool initAndCalibrateMPU(bool captureMountUp) {
  if (!captureMountUp) {
    if (probeMpu(0x68)) {
      mpuI2cAddr = 0x68;
    } else if (probeMpu(0x69)) {
      mpuI2cAddr = 0x69;
    } else {
      return false;
    }

    if (!writeMpuReg(mpuI2cAddr, REG_PWR_MGMT_1, 0x01)) return false;
    delay(50);
    if (!writeMpuReg(mpuI2cAddr, REG_SMPLRT_DIV, 0x09)) return false;
    if (!writeMpuReg(mpuI2cAddr, REG_CONFIG, 0x03)) return false;
    if (!writeMpuReg(mpuI2cAddr, REG_GYRO_CFG, 0x08)) return false;
    if (!writeMpuReg(mpuI2cAddr, REG_ACCEL_CFG, 0x08)) return false;
  }

  Serial.printf("%s MPU-6050 at 0x%02X...\n", captureMountUp ? "Capturing Grip-Zero on" : "Calibrating", mpuI2cAddr);

  float bestRange = 1e6f;
  float bestBias[3] = {0.0f, 0.0f, 0.0f};
  float bestAccel[3] = {0.0f, 0.0f, 1.0f};
  bool foundQuiet = false;

  for (int attempt = 0; attempt < 5; attempt++) {
    float sumG[3] = {0, 0, 0};
    float sumA[3] = {0, 0, 0};
    float minG[3] = {1e6f, 1e6f, 1e6f};
    float maxG[3] = {-1e6f, -1e6f, -1e6f};
    int validCount = 0;

    for (int i = 0; i < CALIBRATION_SAMPLES; i++) {
      float ax, ay, az, gx, gy, gz;
      if (readImu6(ax, ay, az, gx, gy, gz)) {
        sumA[0] += ax; sumA[1] += ay; sumA[2] += az;
        float g[3] = {gx, gy, gz};
        for (int k = 0; k < 3; k++) {
          sumG[k] += g[k];
          if (g[k] < minG[k]) minG[k] = g[k];
          if (g[k] > maxG[k]) maxG[k] = g[k];
        }
        validCount++;
      }
      delay(4);
    }

    if (validCount < CALIBRATION_SAMPLES / 2) return false;

    float range = fmaxf(maxG[0] - minG[0], fmaxf(maxG[1] - minG[1], maxG[2] - minG[2]));
    if (range < bestRange) {
      bestRange = range;
      for (int k = 0; k < 3; k++) {
        bestBias[k] = sumG[k] / validCount;
        bestAccel[k] = sumA[k] / validCount;
      }
    }

    if (range < 12.0f) {
      foundQuiet = true;
      break;
    }
  }

  if (foundQuiet) {
    for (int k = 0; k < 3; k++) gyroBias[k] = bestBias[k];
  } else {
    for (int k = 0; k < 3; k++) gyroBias[k] = 0.0f;
  }

  if (captureMountUp) {
    float m = sqrtf(bestAccel[0]*bestAccel[0] + bestAccel[1]*bestAccel[1] + bestAccel[2]*bestAccel[2]);
    if (m > 0.4f && m < 1.8f) {
      mountUp[0] = bestAccel[0] / m;
      mountUp[1] = bestAccel[1] / m;
      mountUp[2] = bestAccel[2] / m;
      saveMountUpToNVS();
      Serial.printf("Saved Grip-Zero mountUp=(%.3f, %.3f, %.3f)\n", mountUp[0], mountUp[1], mountUp[2]);
    }
  }

  i2cErrorStreak = 0;
  rollAngleRad = 0.0f;
  pitchDeg = 0.0f;
  yawDeg = 0.0f;
  Serial.printf("MPU-6050 ready! Bias=(%.2f, %.2f, %.2f) deg/s\n", gyroBias[0], gyroBias[1], gyroBias[2]);
  return true;
}

// ---------------- Composite HID Dispatch Helpers ----------------
void sendKeyTap(uint8_t modifiers, uint8_t keycode) {
  if (!deviceConnected || !inputKeyboard) return;
  KeyboardReport down = {modifiers, 0, {keycode, 0, 0, 0, 0, 0}};
  inputKeyboard->setValue((uint8_t *)&down, sizeof(down));
  inputKeyboard->notify();
  delay(8);
  KeyboardReport up = {0, 0, {0, 0, 0, 0, 0, 0}};
  inputKeyboard->setValue((uint8_t *)&up, sizeof(up));
  inputKeyboard->notify();
}

void sendConsumerTap(uint8_t bitMask) {
  if (!deviceConnected || !inputConsumer) return;
  inputConsumer->setValue(&bitMask, 1);
  inputConsumer->notify();
  delay(8);
  uint8_t zero = 0;
  inputConsumer->setValue(&zero, 1);
  inputConsumer->notify();
}

void triggerDiscreteAction(uint8_t action, int8_t &wheelAccum) {
  switch (action) {
    case ACT_DPI_CYCLE:
      cfg.activeDpiIdx = (cfg.activeDpiIdx + 1) % 3;
      saveConfigToNVS();
      Serial.printf("DPI sensitivity -> %.2f\n", getActiveSensitivity());
      break;
    case ACT_RECENTER_BIAS:
      recalibrateRequested = true;
      break;
    case ACT_SET_ZERO_GRIP:
      captureZeroGripRequested = true;
      break;
    case ACT_SLEEP_NOW:
      sleepRequested = true;
      break;
    case ACT_SCROLL_UP:   wheelAccum += 1; break;
    case ACT_SCROLL_DOWN: wheelAccum -= 1; break;
    case ACT_VOL_UP:      sendConsumerTap(1 << 0); break;
    case ACT_VOL_DOWN:    sendConsumerTap(1 << 1); break;
    case ACT_MUTE:        sendConsumerTap(1 << 2); break;
    case ACT_PLAY_PAUSE:  sendConsumerTap(1 << 3); break;
    case ACT_NEXT_TRACK:  sendConsumerTap(1 << 4); break;
    case ACT_PREV_TRACK:  sendConsumerTap(1 << 5); break;
    case ACT_SLIDE_NEXT:  sendKeyTap(0x00, 0x4F); break;
    case ACT_SLIDE_PREV:  sendKeyTap(0x00, 0x50); break;
    case ACT_ALT_TAB:     sendKeyTap(0x04, 0x2B); break;
    case ACT_WIN_D:       sendKeyTap(0x08, 0x07); break;
    case ACT_COPY:        sendKeyTap(0x01, 0x06); break;
    case ACT_PASTE:       sendKeyTap(0x01, 0x19); break;
    case ACT_ESC:         sendKeyTap(0x00, 0x29); break;
    case ACT_SPACE:       sendKeyTap(0x00, 0x2C); break;
    case ACT_TOGGLE_MACRO:
      cfg.flags ^= FLAG_MACRO_MODE;
      saveConfigToNVS();
      Serial.printf("Mode toggled -> %s\n", (cfg.flags & FLAG_MACRO_MODE) ? "Macro Pad" : "Air Mouse");
      break;
    case ACT_CUT:         sendKeyTap(0x01, 0x1B); break;
    case ACT_UNDO:        sendKeyTap(0x01, 0x1D); break;
    case ACT_REDO:        sendKeyTap(0x01, 0x1C); break;
    case ACT_SAVE:        sendKeyTap(0x01, 0x16); break;
    case ACT_SELECT_ALL:  sendKeyTap(0x01, 0x04); break;
    case ACT_ENTER:       sendKeyTap(0x00, 0x28); break;
    case ACT_BACKSPACE:   sendKeyTap(0x00, 0x2A); break;
    case ACT_SCREENSHOT:  sendKeyTap(0x0A, 0x16); break;
    case ACT_WIN_TAB:     sendKeyTap(0x08, 0x2B); break;
    case ACT_TOGGLE_DWELL:
      cfg.actions[8] = (cfg.actions[8] > 0) ? 0 : 8;
      saveConfigToNVS();
      Serial.printf("Dwell Auto-Click -> %s\n", cfg.actions[8] > 0 ? "ON (0.8s)" : "OFF");
      break;
    case ACT_DOUBLE_CLICK:
      if (deviceConnected && inputMouse) {
        for (int c = 0; c < 2; c++) {
          MouseReport d = {(uint8_t)(lastSentButtons | 0x01), 0, 0, 0};
          inputMouse->setValue((uint8_t *)&d, sizeof(d));
          inputMouse->notify();
          delay(22);
          MouseReport u = {lastSentButtons, 0, 0, 0};
          inputMouse->setValue((uint8_t *)&u, sizeof(u));
          inputMouse->notify();
          if (c == 0) delay(40);
        }
      }
      break;
    default: break;
  }
}

// ---------------- BLE Initialization ----------------
void initBLEMouse() {
  BLEDevice::init("ESP32 Air Mouse");

  BLESecurity *security = new BLESecurity();
  security->setCapability(ESP_IO_CAP_NONE);
  security->setAuthenticationMode(true, false, true);
  BLEDevice::setSecurityCallbacks(new MouseSecurityCallbacks());

  BLEServer *server = BLEDevice::createServer();
  server->setCallbacks(new MouseServerCallbacks());

  hid = new BLEHIDDevice(server);
  hid->manufacturer()->setValue("Espressif");
  hid->pnp(0x02, 0x05AC, 0x820A, 0x0230);
  hid->hidInfo(0x00, 0x01);
  hid->reportMap((uint8_t *)hidReportDescriptor, sizeof(hidReportDescriptor));

  inputMouse    = hid->inputReport(1);
  inputKeyboard = hid->inputReport(2);
  inputConsumer = hid->inputReport(3);
  inputVendor   = hid->inputReport(4);

  featureConfig = hid->featureReport(5);
  featureConfig->setAccessPermissions(ESP_GATT_PERM_READ | ESP_GATT_PERM_WRITE);
  featureConfig->setCallbacks(new FeatureConfigCallbacks());
  featureConfig->setValue((uint8_t *)&cfg, sizeof(cfg));

  outputVendor  = hid->outputReport(6);
  outputVendor->setAccessPermissions(ESP_GATT_PERM_READ | ESP_GATT_PERM_WRITE);
  outputVendor->setCallbacks(new VendorOutputCallbacks());

  hid->setBatteryLevel(100);
  hid->startServices();

  BLEAdvertising *advertising = BLEDevice::getAdvertising();
  advertising->setAppearance(HID_MOUSE);
  advertising->addServiceUUID(hid->hidService()->getUUID());
  advertising->setScanResponse(true);
  advertising->setMinPreferred(0x06);
  advertising->setMaxPreferred(0x12);
  BLEDevice::startAdvertising();

  Serial.println("BLE Composite HID (6 Buttons + GripZero + Vendor) advertising as 'ESP32 Air Mouse'");
}

int8_t clampMouseAxis(float value) {
  if (value > 127.0f) return 127;
  if (value < -127.0f) return -127;
  return (int8_t)value;
}

void initButtons() {
  Serial.print("Buttons initial state: ");
  for (int i = 0; i < NUM_BUTTONS; i++) {
    btnState[i].pin = BTN_PINS[i];
    btnState[i].name = BTN_NAMES[i];
    pinMode(btnState[i].pin, INPUT_PULLUP);
    bool pressed = (digitalRead(btnState[i].pin) == LOW);
    btnState[i].stablePressed = pressed;
    btnState[i].lastRawPressed = pressed;
    btnState[i].lastChangeMs = millis();
    btnState[i].lastStableMs = millis();
    Serial.printf("%s(GPIO%d)=%s ", btnState[i].name, btnState[i].pin, pressed ? "LOW!" : "HIGH");
  }
  Serial.println();
}

void pollInputs(uint32_t now, uint8_t &mouseButtonsMask, uint8_t &physBtnMask, bool &clutchHeld, int8_t &wheelDelta) {
  mouseButtonsMask = 0;
  physBtnMask = 0;
  clutchHeld = false;
  int wheelSum = 0;
  const uint8_t *activeActions = (cfg.flags & FLAG_MACRO_MODE) ? macroActions : cfg.actions;

  for (int i = 0; i < NUM_BUTTONS; i++) {
    bool rawPressed = (digitalRead(btnState[i].pin) == LOW);
    if (rawPressed != btnState[i].lastRawPressed) {
      btnState[i].lastRawPressed = rawPressed;
      btnState[i].lastChangeMs = now;
    }

    uint8_t act = activeActions[i];
    // Asymmetric debounce: instant response on press (after DEBOUNCE_MS idle), full DEBOUNCE_MS hold on release
    bool edge = false;
    if (!btnState[i].stablePressed && rawPressed && (now - btnState[i].lastStableMs) >= DEBOUNCE_MS) {
      btnState[i].stablePressed = true;
      btnState[i].lastStableMs = now;
      edge = true;
    } else if (btnState[i].stablePressed && !rawPressed && (now - btnState[i].lastChangeMs) >= DEBOUNCE_MS) {
      btnState[i].stablePressed = false;
      btnState[i].lastStableMs = now;
      edge = true;
    }
    if (edge) {
      Serial.printf("BTN %s (GPIO %d): %s\n", btnState[i].name, btnState[i].pin, btnState[i].stablePressed ? "PRESSED" : "RELEASED");

      if (btnState[i].stablePressed && act >= ACT_DPI_CYCLE) {
        int8_t tmpW = 0;
        triggerDiscreteAction(act, tmpW);
        wheelSum += tmpW;
      }
    }

    if (btnState[i].stablePressed) {
      physBtnMask |= (1 << i);
      switch (act) {
        case ACT_MOUSE_LEFT:    mouseButtonsMask |= (1 << 0); break;
        case ACT_MOUSE_RIGHT:   mouseButtonsMask |= (1 << 1); break;
        case ACT_MOUSE_MIDDLE:  mouseButtonsMask |= (1 << 2); break;
        case ACT_MOUSE_BACK:    mouseButtonsMask |= (1 << 3); break;
        case ACT_MOUSE_FORWARD: mouseButtonsMask |= (1 << 4); break;
        case ACT_CLUTCH:        clutchHeld = true; break;
        default: break;
      }
    }
  }

  if (cfg.flags & FLAG_INVERT_WHEEL) wheelSum = -wheelSum;
  if (wheelSum > 127) wheelSum = 127;
  if (wheelSum < -127) wheelSum = -127;
  wheelDelta = (int8_t)wheelSum;
}

void enterDeepSleep() {
  Serial.println("Entering deep sleep (press Button 4 / GPIO 25 to wake)...");
  Serial.flush();

  // Wait until wake button (and combo partner B3) are released so release doesn't interrupt sleep entry
  uint32_t waitStart = millis();
  while ((digitalRead((int)WAKE_BTN_GPIO) == LOW || digitalRead(BTN_PINS[2]) == LOW) && (millis() - waitStart < 3000)) {
    delay(20);
  }
  delay(80);

  if (mpuReady) {
    writeMpuReg(mpuI2cAddr, REG_PWR_MGMT_1, 0x40);  // Put MPU-6050 into hardware sleep
  }

  BLEDevice::getAdvertising()->stop();
  delay(50);

  rtc_gpio_init(WAKE_BTN_GPIO);
  rtc_gpio_set_direction(WAKE_BTN_GPIO, RTC_GPIO_MODE_INPUT_ONLY);
  rtc_gpio_pullup_en(WAKE_BTN_GPIO);
  rtc_gpio_pulldown_dis(WAKE_BTN_GPIO);
  esp_sleep_enable_ext0_wakeup(WAKE_BTN_GPIO, 0);
  esp_deep_sleep_start();
}

void setup() {
  Serial.begin(115200);
  delay(200);
  rtc_gpio_deinit(WAKE_BTN_GPIO);

  bool wokeFromSleep = (esp_sleep_get_wakeup_cause() == ESP_SLEEP_WAKEUP_EXT0);
  Serial.printf("\n=== ESP32 BLE Air Mouse v%u.%u (%s) ===\n",
                FW_MAJOR, FW_MINOR, wokeFromSleep ? "Woke from Sleep" : "Cold Boot");

  loadConfigFromNVS();
  initButtons();

  if (wokeFromSleep) {
    uint32_t wStart = millis();
    while (digitalRead((int)WAKE_BTN_GPIO) == LOW && (millis() - wStart < 1000)) {
      delay(10);
    }
    btnState[3].stablePressed = false;
    btnState[3].lastRawPressed = false;
  }

  Wire.begin(I2C_SDA_PIN, I2C_SCL_PIN);
  Wire.setClock(100000);
  Wire.setTimeOut(50);

  mpuReady = initAndCalibrateMPU(false);
  if (!mpuReady) {
    Serial.println("WARNING: MPU-6050 not detected at 0x68/0x69. Retrying...");
  }

  initBLEMouse();
  lastActivityMs = millis();
}

void loop() {
  uint32_t now = millis();

  if (rebootPending && (now - rebootRequestMs) >= 350) {
    ESP.restart();
  }

  if (restartAdvPending && !deviceConnected && (now - disconnectMs) >= 150) {
    restartAdvPending = false;
    BLEDevice::startAdvertising();
    Serial.println("BLE advertising restarted");
  }

  if (otaActive) {
    lastActivityMs = now;
    delay(5);
    return;
  }

  if (sleepRequested) {
    sleepRequested = false;
    enterDeepSleep();
  }

  if (calibrateFwdRequested) {
    calibrateFwdRequested = false;
    lastActivityMs = now;
    if (mpuReady) calibrateForwardAxisByUpTilt();
  } else if (captureZeroGripRequested) {
    captureZeroGripRequested = false;
    lastActivityMs = now;
    if (mpuReady) {
      initAndCalibrateMPU(true);
      gravVec = basisUp;
    }
  } else if (recalibrateRequested) {
    recalibrateRequested = false;
    lastActivityMs = now;
    if (mpuReady) {
      initAndCalibrateMPU(false);
      gravVec = basisUp;
    }
  }

  if (macroSyncRequested && deviceConnected) {
    macroSyncRequested = false;
    sendMacroConfigPacket();
  }

  static uint32_t lastMpuRetryMs = 0;
  static uint32_t lastReportMs = 0;
  if (now - lastReportMs < REPORT_INTERVAL_MS) {
    delay(1);
    return;
  }
  lastReportMs = now;

  uint8_t btnMask = 0;
  uint8_t physBtnMask = 0;
  bool clutchHeld = false;
  int8_t wheelDelta = 0;
  pollInputs(now, btnMask, physBtnMask, clutchHeld, wheelDelta);

  // Hold B3 (GPIO 25) + B4 (GPIO 27) together for 1.5s to enter sleep immediately
  static uint32_t comboStartMs = 0;
  if (btnState[2].stablePressed && btnState[3].stablePressed) {
    if (comboStartMs == 0) comboStartMs = now;
    else if (now - comboStartMs >= 1500) {
      enterDeepSleep();
    }
  } else {
    comboStartMs = 0;
  }

  // Hold B5 (GPIO 19) + B6 (GPIO 13) together for 1.0s to toggle Air Mouse <-> Macro Pad
  static uint32_t modeComboStartMs = 0;
  static bool modeComboFired = false;
  if (btnState[4].stablePressed && btnState[5].stablePressed) {
    if (modeComboStartMs == 0) modeComboStartMs = now;
    else if (!modeComboFired && (now - modeComboStartMs >= 1000)) {
      modeComboFired = true;
      cfg.flags ^= FLAG_MACRO_MODE;
      saveConfigToNVS();
      Serial.printf("Mode toggled (B5+B6) -> %s\n", (cfg.flags & FLAG_MACRO_MODE) ? "Macro Pad" : "Air Mouse");
    }
  } else {
    modeComboStartMs = 0;
    modeComboFired = false;
  }

  for (int i = 0; i < NUM_BUTTONS; i++) {
    if (btnState[i].stablePressed) {
      lastActivityMs = now;
      break;
    }
  }

  int8_t moveX = 0;
  int8_t moveY = 0;

  if (!mpuReady) {
    if (now - lastMpuRetryMs >= 2000) {
      lastMpuRetryMs = now;
      Wire.begin(I2C_SDA_PIN, I2C_SCL_PIN);
      Wire.setClock(100000);
      mpuReady = initAndCalibrateMPU(false);
    }
  } else {
    float axG = 0.0f, ayG = 0.0f, azG = 0.0f;
    float rawGx = 0.0f, rawGy = 0.0f, rawGz = 0.0f;
    if (!readImu6(axG, ayG, azG, rawGx, rawGy, rawGz)) {
      i2cErrorStreak++;
      if (i2cErrorStreak >= 10) {
        Serial.println("WARNING: I2C read failed 10x - reinitializing MPU-6050...");
        mpuReady = false;
      }
    } else {
      i2cErrorStreak = 0;

      // 3-axis raw stationarity-based zero-rate bias tracker
      static float refG[3] = {0, 0, 0};
      static float sumStill[3] = {0, 0, 0};
      static int stillCount = 0;
      constexpr float STILL_JITTER_DPS = 2.5f;
      constexpr float MAX_REAL_BIAS_DPS = 25.0f;

      bool allBounded = fabsf(rawGx) < MAX_REAL_BIAS_DPS && fabsf(rawGy) < MAX_REAL_BIAS_DPS && fabsf(rawGz) < MAX_REAL_BIAS_DPS;
      bool allStill   = fabsf(rawGx - refG[0]) < STILL_JITTER_DPS && fabsf(rawGy - refG[1]) < STILL_JITTER_DPS && fabsf(rawGz - refG[2]) < STILL_JITTER_DPS;

      if (allBounded && allStill) {
        sumStill[0] += rawGx;
        sumStill[1] += rawGy;
        sumStill[2] += rawGz;
        stillCount++;
        if (stillCount >= AUTO_ZERO_STILL_SAMPLES) {
          float mean[3] = {sumStill[0] / stillCount, sumStill[1] / stillCount, sumStill[2] / stillCount};
          for (int k = 0; k < 3; k++) {
            if (fabsf(mean[k] - gyroBias[k]) > 4.0f) gyroBias[k] = mean[k];
            else gyroBias[k] = 0.90f * gyroBias[k] + 0.10f * mean[k];
            sumStill[k] = mean[k];
            refG[k] = mean[k];
          }
          stillCount = 1;
        }
      } else {
        refG[0] = rawGx; refG[1] = rawGy; refG[2] = rawGz;
        sumStill[0] = rawGx; sumStill[1] = rawGy; sumStill[2] = rawGz;
        stillCount = 1;
      }

      // Project raw accel & de-biased gyro into calibrated hand basis + room-gravity frame
      Vec3 accS = {axG, ayG, azG};
      Vec3 gyrS = {rawGx - gyroBias[0], rawGy - gyroBias[1], rawGz - gyroBias[2]};

      // Update body-frame world-UP vector (gravVec) by gyro rotation + accel fusion
      constexpr float DT_RAD = 0.01f * 0.0174532925f;
      float wx = gyrS.x * DT_RAD;
      float wy = gyrS.y * DT_RAD;
      float wz = gyrS.z * DT_RAD;
      Vec3 nextG = {
        gravVec.x - (wy * gravVec.z - wz * gravVec.y),
        gravVec.y - (wz * gravVec.x - wx * gravVec.z),
        gravVec.z - (wx * gravVec.y - wy * gravVec.x)
      };

      float accMag = sqrtf(dot3(accS, accS));
      if (accMag > 0.55f && accMag < 1.55f) {
        Vec3 accDir = {accS.x / accMag, accS.y / accMag, accS.z / accMag};
        gravVec = norm3({
          0.94f * nextG.x + 0.06f * accDir.x,
          0.94f * nextG.y + 0.06f * accDir.y,
          0.94f * nextG.z + 0.06f * accDir.z
        });
      } else {
        gravVec = norm3(nextG);
      }

      // Compute 3D pitch & roll telemetry from smoothed gravVec
      float gRight = dot3(gravVec, basisRight);
      float gFwd   = dot3(gravVec, basisFwd);
      float gUp    = dot3(gravVec, basisUp);
      rollAngleRad = atan2f(-gRight, gUp);
      pitchDeg = atan2f(gFwd, sqrtf(gRight * gRight + gUp * gUp)) * 57.29578f;

      // Room-vertical yaw (no cos(pitch) slowdown when pointing steep UP!) & horizontal right axis
      Vec3 hRight = cross3(basisFwd, gravVec);
      if (dot3(hRight, hRight) > 0.04f) {
        lastWorldRight = norm3(hRight);
      } else {
        // Near vertical (+-80 deg), smoothly keep lastWorldRight orthogonalized to gravVec
        float proj = dot3(lastWorldRight, gravVec);
        lastWorldRight = norm3({
          lastWorldRight.x - proj * gravVec.x,
          lastWorldRight.y - proj * gravVec.y,
          lastWorldRight.z - proj * gravVec.z
        });
      }

      float wRoomYaw   = dot3(gyrS, gravVec);
      float wRoomPitch = dot3(gyrS, lastWorldRight);
      float wRight     = dot3(gyrS, basisRight);
      float wUp        = dot3(gyrS, basisUp);

      float activeYawRate   = (cfg.flags & FLAG_ROLL_COMP) ? wRoomYaw : wUp;
      float activePitchRate = (cfg.flags & FLAG_ROLL_COMP) ? wRoomPitch : wRight;

      float dz = (float)cfg.deadzone10 / 10.0f;
      if (fabsf(activeYawRate) >= dz || fabsf(activePitchRate) >= dz) {
        lastActivityMs = now;
      }
      if (fabsf(activeYawRate) < dz)   { activeYawRate = 0.0f; remX = 0.0f; }
      if (fabsf(activePitchRate) < dz) { activePitchRate = 0.0f; remY = 0.0f; }

      yawDeg += (-wRoomYaw) * 0.01f;
      if (yawDeg > 80.0f) yawDeg = 80.0f;
      if (yawDeg < -80.0f) yawDeg = -80.0f;

      static uint8_t prevMouseBtnMask = 0;
      static uint32_t clickFreezeStartMs = 0;
      static uint32_t releaseFreezeUntilMs = 0;
      static int8_t histMoveX[8] = {0};
      static int8_t histMoveY[8] = {0};
      static uint8_t histHead = 0;

      uint8_t clickBits = (btnMask & 0x07);
      uint8_t prevClickBits = (prevMouseBtnMask & 0x07);
      bool clickPressedEdge = (clickBits != 0 && prevClickBits == 0);
      if (clickPressedEdge) {
        clickFreezeStartMs = now;
      } else if (clickBits == 0 && prevClickBits != 0) {
        releaseFreezeUntilMs = now + 110;
      }
      prevMouseBtnMask = btnMask;

      bool clickFreeze = (cfg.flags & FLAG_CLICK_ASSIST) &&
                         ((clickBits != 0 && (now - clickFreezeStartMs) < 200) ||
                          ((int32_t)(releaseFreezeUntilMs - now) > 0));
      bool pausePointer = clutchHeld || clickFreeze || ((cfg.flags & FLAG_MACRO_MODE) && (cfg.flags & FLAG_MACRO_PAUSE));
      if (pausePointer) {
        remX = 0.0f;
        remY = 0.0f;
      } else {
        float yawRate = activeYawRate;
        float pitchRate = activePitchRate;

        float sens = getActiveSensitivity();
        float speed = sqrtf(yawRate * yawRate + pitchRate * pitchRate);
        if (cfg.flags & FLAG_CLICK_ASSIST && speed < 12.0f) {
          sens *= 0.45f + 0.55f * (speed / 12.0f);
        }
        if (cfg.flags & FLAG_ACCEL) {
          float boost = 0.70f + fminf(speed / 90.0f, 1.4f);
          sens *= boost;
        }

        float deltaX = ((cfg.flags & FLAG_INVERT_X) ? yawRate : -yawRate) * sens + remX;
        float deltaY = ((cfg.flags & FLAG_INVERT_Y) ? pitchRate : -pitchRate) * sens + remY;

        moveX = clampMouseAxis(truncf(deltaX));
        moveY = clampMouseAxis(truncf(deltaY));

        remX = deltaX - (float)moveX;
        remY = deltaY - (float)moveY;
      }

      // Click-Guard Backtrack: undo up to 40ms of pre-click switch-press jolt if aiming steadily beforehand
      if (clickPressedEdge && (cfg.flags & FLAG_CLICK_ASSIST) && deviceConnected && inputMouse) {
        int joltX = 0, joltY = 0, priorX = 0, priorY = 0;
        for (int k = 0; k < 4; k++) {
          uint8_t idx = (uint8_t)((histHead + 7 - k) & 7);
          joltX += histMoveX[idx];
          joltY += histMoveY[idx];
        }
        for (int k = 4; k < 8; k++) {
          uint8_t idx = (uint8_t)((histHead + 7 - k) & 7);
          priorX += histMoveX[idx];
          priorY += histMoveY[idx];
        }
        if ((joltX != 0 || joltY != 0) &&
            (abs(joltX) + abs(joltY) <= 22) &&
            (abs(priorX) + abs(priorY) <= 10)) {
          MouseReport rewindRep = {lastSentButtons, clampMouseAxis((float)-joltX), clampMouseAxis((float)-joltY), 0};
          inputMouse->setValue((uint8_t *)&rewindRep, sizeof(rewindRep));
          inputMouse->notify();
          delay(4);
        }
        memset(histMoveX, 0, sizeof(histMoveX));
        memset(histMoveY, 0, sizeof(histMoveY));
      } else {
        histMoveX[histHead] = moveX;
        histMoveY[histHead] = moveY;
        histHead = (uint8_t)((histHead + 1) & 7);
      }

      // Dwell Auto-Click Assist: point, hold steady, auto left-clicks cleanly without button shake
      static bool dwellArmed = false;
      static uint32_t dwellStillStartMs = 0;
      uint8_t dwellUnits = cfg.actions[8];
      if (dwellUnits == 0 || dwellUnits > 30 || pausePointer || !deviceConnected || clickBits != 0) {
        dwellArmed = false;
        dwellStillStartMs = now;
      } else {
        float speed = sqrtf(activeYawRate * activeYawRate + activePitchRate * activePitchRate);
        if (speed >= fmaxf(dz, 7.0f)) {
          dwellArmed = true;
          dwellStillStartMs = now;
        } else if (dwellArmed && (now - dwellStillStartMs) >= (uint32_t)dwellUnits * 100UL) {
          dwellArmed = false;
          lastActivityMs = now;
          if (inputMouse) {
            MouseReport downRep = {(uint8_t)(btnMask | 0x01), 0, 0, 0};
            inputMouse->setValue((uint8_t *)&downRep, sizeof(downRep));
            inputMouse->notify();
            delay(25);
            MouseReport upRep = {btnMask, 0, 0, 0};
            inputMouse->setValue((uint8_t *)&upRep, sizeof(upRep));
            inputMouse->notify();
            lastSentButtons = btnMask;
          }
        }
      }
    }
  }

  bool buttonsChanged = (btnMask != lastSentButtons);
  if (buttonsChanged || moveX != 0 || moveY != 0 || wheelDelta != 0) {
    if (deviceConnected && inputMouse) {
      MouseReport report = {btnMask, moveX, moveY, wheelDelta};
      inputMouse->setValue((uint8_t *)&report, sizeof(report));
      inputMouse->notify();
      lastSentButtons = btnMask;
    }
  }

  // Stream live 3D orientation at ~30 Hz over Vendor HID Input Report 4
  static uint32_t lastTelMs = 0;
  if (deviceConnected && inputVendor && (now - lastTelMs >= 33)) {
    BLE2902 *ven2902 = (BLE2902 *)inputVendor->getDescriptorByUUID((uint16_t)0x2902);
    if (ven2902 && ven2902->getNotifications()) {
      lastTelMs = now;
      VendorInputPacket pkt;
      pkt.pktType = 0x01;
      pkt.pitch10 = (int16_t)(pitchDeg * 10.0f);
      pkt.roll10  = (int16_t)(rollAngleRad * 57.29578f * 10.0f);
      pkt.yaw10   = (int16_t)(yawDeg * 10.0f);
      bool macroMode = (cfg.flags & FLAG_MACRO_MODE) != 0;
      bool dwellOn = (cfg.actions[8] > 0);
      pkt.status  = (clutchHeld ? 1 : 0) | (mpuReady ? 2 : 0) | ((cfg.activeDpiIdx & 0x03) << 2) | (macroMode ? (1 << 4) : 0) | (dwellOn ? (1 << 5) : 0);
      pkt.btnMask = physBtnMask;
      pkt.fwMinor = FW_MINOR;
      inputVendor->setValue((uint8_t *)&pkt, sizeof(pkt));
      inputVendor->notify();
    }
  }

  // Auto-sleep after configured inactivity timeout (actions[7] = minutes, 0 = disabled)
  uint8_t sleepMin = cfg.actions[7];
  if (sleepMin > 0 && sleepMin <= 60 && (now - lastActivityMs) >= (uint32_t)sleepMin * 60000UL) {
    enterDeepSleep();
  }
}
