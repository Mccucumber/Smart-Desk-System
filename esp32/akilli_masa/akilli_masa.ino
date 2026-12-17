#include <WiFi.h>
#include <HTTPClient.h>
#include <SPI.h>
#include <MFRC522.h>
#include <ESP32Servo.h>
#include <ArduinoJson.h>

// =========================================================================
// 1. ÇALIŞMA VE TEST MODU AYARLARI
// =========================================================================
// false -> Fiziksel sensörler henüz takılı değilken Seri Port'tan ('1', '2', '0') test yapar.
// true  -> Gerçek sensörlerden (RC522, HC-SR04, PIR, LM35) veri okur.
#define SENSORS_CONNECTED false

// true  -> C# Backend OLMADAN tek başına donanım ve kişisel Wi-Fi testi yapar.
// false -> C# Backend'e HTTP POST atar ve onay/kilit komutlarını sunucudan alır.
#define STANDALONE_TEST_MODE false

// =========================================================================
// 2. MASA VE AĞ KONFİGÜRASYONU (2. ESP32 İÇİN MASA BİLGİLERİNİ DEĞİŞTİRİN!)
// =========================================================================
const char* DESK_ID    = "MASA-01";            // 2. kartta -> "MASA-02"
const char* DESK_NAME  = "Çalışma Masası 1";   // 2. kartta -> "Çalışma Masası 2"

// Bilgisayarın hotspot ağındaki güncel IPv4 adresini yazın
const char* SERVER_URL = "http://10.67.206.74:5000/api/desks/telemetry";

// Telefon Hotspot Bilgileri
const char* HOTSPOT_SSID = "mi BOMBO";
const char* HOTSPOT_PASS = "berkbayraktar";

// =========================================================================
// 3. PİN TANIMLAMALARI VE EŞİK DEĞERLERİ
// =========================================================================
#define RST_PIN       22
#define SS_PIN        5
#define TRIG_PIN      13
#define ECHO_PIN      14
#define PIR_PIN       25
#define LM35_PIN      34   // LM35 VCC -> VIN (5V)
#define SERVO_PIN     16
#define DESK_LAMP_PIN 27

#define SERVO_UNLOCK_ANGLE 0    // Kilit açık
#define SERVO_LOCK_ANGLE   90   // Kilit kapalı (mola)
#define LEG_DISTANCE_CM    45   // Masa altı bacak algılama sınırı (cm)

// =========================================================================
// 4. NESNELER VE DURUM DEĞİŞKENLERİ
// =========================================================================
MFRC522 rfid(SS_PIN, RST_PIN);
Servo lockServo;

String currentCardUid = "";
int cardMissCounter   = 0;
const int CARD_MISS_LIMIT = 3;

bool accessGranted  = false;
bool isBreakLocked  = false;
bool isLampOn       = false;
String lastRejectedUid = "";
int currentServoPos = -1;

bool softApActive   = false;
String activeApSsid = "";
String activeApPass = "";

unsigned long lastRfidCheckTime = 0;
unsigned long lastTelemetryTime = 0;

const unsigned long RFID_INTERVAL      = 200;
const unsigned long TELEMETRY_INTERVAL = 2500;

void updateDeskLamp(bool occupied, bool onBreak) {
  bool cardRejected = currentCardUid != "" && !accessGranted; // Yetkisiz kartta lamba yanmaz
  bool targetState = occupied && !onBreak && !cardRejected;
  if (isLampOn != targetState) {
    isLampOn = targetState;
    digitalWrite(DESK_LAMP_PIN, isLampOn ? HIGH : LOW);
    Serial.printf("[LAMBA] Calisma Isigi: %s\n", isLampOn ? "ACIK" : "KAPALI");
  }
}

// Reddedilen kart için masadaki uyarı: lamba 3 kez yanıp söner (kart başına bir kez)
void warnRejectedCard() {
  if (currentCardUid == "" || accessGranted) {
    lastRejectedUid = "";
    return;
  }
  if (currentCardUid == lastRejectedUid) return;
  lastRejectedUid = currentCardUid;
  Serial.printf("[HATA] Kart reddedildi: %s\n", currentCardUid.c_str());
  for (int i = 0; i < 3; i++) {
    digitalWrite(DESK_LAMP_PIN, HIGH);
    delay(150);
    digitalWrite(DESK_LAMP_PIN, LOW);
    delay(150);
  }
  isLampOn = false;
}

void setServoLock(bool lock) {
  isBreakLocked = lock;
  int targetAngle = lock ? SERVO_LOCK_ANGLE : SERVO_UNLOCK_ANGLE;
  if (currentServoPos != targetAngle) {
    lockServo.write(targetAngle);
    currentServoPos = targetAngle;
    Serial.printf("[SERVO] Kilit Durumu: %s (%d derece)\n", lock ? "KILITLI (MOLA)" : "ACIK", targetAngle);
  }
  updateDeskLamp(currentCardUid != "", isBreakLocked);
}

void updatePersonalWifi(bool enable, String ssid, String password) {
  if (enable) {
    if (!softApActive || activeApSsid != ssid || activeApPass != password) {
      WiFi.softAP(ssid.c_str(), password.c_str());
      softApActive = true;
      activeApSsid = ssid;
      activeApPass = password;
      Serial.printf("[WIFI-AP] Kisisel Wi-Fi ACILDI -> SSID: %s | Sifre: %s | IP: %s\n",
                    ssid.c_str(), password.c_str(), WiFi.softAPIP().toString().c_str());
    }
  } else {
    if (softApActive) {
      WiFi.softAPdisconnect(true);
      softApActive = false;
      activeApSsid = "";
      activeApPass = "";
      Serial.println("[WIFI-AP] Kisisel Wi-Fi KAPATILDI.");
    }
  }
}

void connectToUpstreamWifi() {
  if (STANDALONE_TEST_MODE) return;

  WiFi.mode(WIFI_AP_STA);
  WiFi.setHostname(DESK_ID);

  Serial.printf("[WIFI-STA] Hotspot (%s) agina baglaniliyor...\n", HOTSPOT_SSID);
  WiFi.begin(HOTSPOT_SSID, HOTSPOT_PASS);

  int retry = 0;
  while (WiFi.status() != WL_CONNECTED && retry < 30) {
    delay(500);
    Serial.print(".");
    retry++;
  }

  if (WiFi.status() == WL_CONNECTED) {
    Serial.printf("\n[WIFI-STA] Baglandi! (%s) Yerel IP: %s\n",
                  DESK_ID, WiFi.localIP().toString().c_str());
  } else {
    Serial.println("\n[WIFI-STA] Baglanti kurulamadi, sonraki dongude tekrar denenecek.");
  }
}

float readTemperatureC() {
  if (!SENSORS_CONNECTED) return 24.0;
  uint32_t totalMv = 0;
  for (int i = 0; i < 16; i++) {
    totalMv += analogReadMilliVolts(LM35_PIN);
    delayMicroseconds(200);
  }
  float avgMv = totalMv / 16.0;
  return round((avgMv / 10.0) * 10.0) / 10.0;
}

long readDistanceCm() {
  if (!SENSORS_CONNECTED) return 999;
  digitalWrite(TRIG_PIN, LOW);
  delayMicroseconds(2);
  digitalWrite(TRIG_PIN, HIGH);
  delayMicroseconds(10);
  digitalWrite(TRIG_PIN, LOW);

  long duration = pulseIn(ECHO_PIN, HIGH, 25000);
  if (duration == 0) return 999;
  long cm = (duration * 0.0343) / 2;
  return (cm <= 0) ? 999 : cm;
}

String pollRfidReader() {
  byte bufferATQA[2];
  byte bufferSize = sizeof(bufferATQA);
  MFRC522::StatusCode status = rfid.PICC_WakeupA(bufferATQA, &bufferSize);

  if (status == MFRC522::STATUS_OK || status == MFRC522::STATUS_COLLISION) {
    if (rfid.PICC_ReadCardSerial()) {
      String uid = "";
      for (byte i = 0; i < rfid.uid.size; i++) {
        if (rfid.uid.uidByte[i] < 0x10) uid += "0";
        uid += String(rfid.uid.uidByte[i], HEX);
      }
      uid.toUpperCase();
      rfid.PICC_HaltA();
      rfid.PCD_StopCrypto1();
      return uid;
    }
  }
  return "";
}

void updateCardState() {
  if (!SENSORS_CONNECTED) return; // Sensörsüz modda kart Seri Port'tan ('1','2','0') yönetilir
  if (isBreakLocked && currentCardUid != "") return;

  String detectedUid = pollRfidReader();
  if (detectedUid != "") {
    cardMissCounter = 0;
    if (currentCardUid != detectedUid) {
      currentCardUid = detectedUid;
      Serial.printf("\n[RFID] Kart Yerlestirildi -> UID: %s\n", currentCardUid.c_str());

      if (STANDALONE_TEST_MODE) {
        accessGranted = true;
        String testSsid = String(DESK_ID) + "-" + currentCardUid;
        updatePersonalWifi(true, testSsid, "12345678");
      }
    }
  } else {
    if (currentCardUid != "") {
      cardMissCounter++;
      if (cardMissCounter >= CARD_MISS_LIMIT) {
        Serial.printf("\n[RFID] Kart Cikarildi -> Eski UID: %s\n", currentCardUid.c_str());
        currentCardUid  = "";
        cardMissCounter = 0;
        accessGranted   = false;
        setServoLock(false);
        updatePersonalWifi(false, "", "");
      }
    }
  }
}

void processTelemetryAndSync() {
  long distanceCm   = readDistanceCm();
  bool motion       = SENSORS_CONNECTED ? (digitalRead(PIR_PIN) == HIGH) : false;
  float temperature = readTemperatureC();

  bool legDetected = (distanceCm < LEG_DISTANCE_CM);
  // Yalnızca sunucunun onayladığı kart masayı dolu yapar; başkasının kartı (reddedilen) dolu sayılmaz
  bool isOccupied  = (currentCardUid != "" && accessGranted) || (legDetected && motion);

  updateDeskLamp(isOccupied, isBreakLocked);

  StaticJsonDocument<512> doc;
  doc["deskId"]      = DESK_ID;
  doc["deskName"]    = DESK_NAME;
  doc["isOccupied"]  = isOccupied;
  doc["isBreak"]     = isBreakLocked;
  if (currentCardUid == "") {
    doc["cardUid"] = nullptr;
  } else {
    doc["cardUid"] = currentCardUid;
  }
  doc["temperature"] = temperature;
  doc["distanceCm"]  = (int)distanceCm;
  doc["motion"]      = motion;

  String payload;
  serializeJson(doc, payload);

  Serial.printf("[DURUM] %s | Kart: %s | Mola: %s | AltMesafe: %ld cm | PIR: %s | Sicaklik: %.1f C | WiFi-AP: %s\n",
                isOccupied ? "DOLU" : "BOS ",
                currentCardUid == "" ? "YOK" : currentCardUid.c_str(),
                isBreakLocked ? "EVET" : "HAYIR",
                distanceCm,
                motion ? "HAREKET VAR" : "YOK",
                temperature,
                softApActive ? activeApSsid.c_str() : "KAPALI");

  if (!STANDALONE_TEST_MODE) {
    if (WiFi.status() != WL_CONNECTED) {
      connectToUpstreamWifi();
      return;
    }

    HTTPClient http;
    http.begin(SERVER_URL);
    http.setTimeout(2000);
    http.addHeader("Content-Type", "application/json");
    int httpCode = http.POST(payload);

    if (httpCode == 200) {
      String response = http.getString();
      StaticJsonDocument<384> resDoc;
      DeserializationError err = deserializeJson(resDoc, response);

      if (!err) {
        accessGranted = resDoc["accessGranted"] | false;
        updateDeskLamp(isOccupied, isBreakLocked);
        warnRejectedCard();

        if (!resDoc["lockCommand"].isNull()) {
          bool cmdLock = resDoc["lockCommand"];
          // Molada kart öğrencinin yanındadır: cep yalnızca boşken kilitlenir, içinde kart varken asla
          setServoLock(cmdLock && currentCardUid == "");
          updateDeskLamp(isOccupied, isBreakLocked);
        }

        if (resDoc.containsKey("wifiConfig")) {
          bool apEnabled     = resDoc["wifiConfig"]["enabled"] | false;
          String defaultSsid = String(DESK_ID) + "-OZEL";
          String apSsid      = resDoc["wifiConfig"]["ssid"] | defaultSsid;
          String apPass      = resDoc["wifiConfig"]["password"] | "12345678";
          updatePersonalWifi(apEnabled && accessGranted && currentCardUid != "", apSsid, apPass);
        }
      } else {
        Serial.printf("[HTTP] JSON hatasi: %s\n", err.c_str());
      }
    } else if (httpCode > 0) {
      Serial.printf("[HTTP HATA] Sunucu %d dondu: %s\n", httpCode, http.getString().c_str());
    } else {
      Serial.printf("[HTTP HATA] Sunucuya ulasilamadi (%s). IP/port/firewall kontrol edin.\n",
                    http.errorToString(httpCode).c_str());
    }
    http.end();
  }
}

void setup() {
  Serial.begin(115200);
  delay(800);

  Serial.println("\n==================================================");
  Serial.printf(" AKILLI CALISMA MASASI BASLATILIYOR (%s)\n", DESK_ID);
  Serial.printf(" Mod: %s | Sensorler: %s\n",
                STANDALONE_TEST_MODE ? "SUNUCUSUZ TEST" : "C# BACKEND BAGLANTILI",
                SENSORS_CONNECTED ? "AKTIF" : "SIMULASYON");
  Serial.println(" Komutlar: [b] Mola Kilidi | [s] Anlik Telemetri");
  if (!SENSORS_CONNECTED) {
    Serial.println(" Simulasyon: [1] Burak Karti | [2] Zeynep Karti | [0] Kart Cikar");
  }
  Serial.println("==================================================\n");

  pinMode(TRIG_PIN, OUTPUT);
  pinMode(ECHO_PIN, INPUT);
  pinMode(PIR_PIN, INPUT);
  pinMode(DESK_LAMP_PIN, OUTPUT);
  digitalWrite(DESK_LAMP_PIN, LOW);

  if (SENSORS_CONNECTED) {
    SPI.begin();
    rfid.PCD_Init();
    delay(50);

    byte version = rfid.PCD_ReadRegister(rfid.VersionReg);
    if (version == 0x00 || version == 0xFF) {
      Serial.println("[UYARI] RC522 RFID modulu algilanamadi! SPI ve 3.3V kablolarini kontrol edin.");
    } else {
      Serial.printf("[OK] RC522 RFID Modulu Hazir (Firmware: 0x%02X)\n", version);
    }
  }

  lockServo.attach(SERVO_PIN);
  setServoLock(false);

  WiFi.softAPdisconnect(true);
  WiFi.mode(WIFI_AP_STA);
  if (!STANDALONE_TEST_MODE) {
    connectToUpstreamWifi();
  }
}

void loop() {
  unsigned long now = millis();

  if (now - lastRfidCheckTime >= RFID_INTERVAL) {
    updateCardState();
    lastRfidCheckTime = now;
  }

  // Seri Port komutları
  if (Serial.available() > 0) {
    char cmd = Serial.read();
    if (!SENSORS_CONNECTED && cmd == '1') {
      currentCardUid = "A3F9120B";
      if (STANDALONE_TEST_MODE) {
        accessGranted = true;
        updatePersonalWifi(true, String(DESK_ID) + "-A3F9120B", "12345678");
      }
      Serial.println("\n[SIMULASYON] Burak Kahveci karti (A3F9120B) takildi.");
      processTelemetryAndSync();
      lastTelemetryTime = now;
    } else if (!SENSORS_CONNECTED && cmd == '2') {
      currentCardUid = "B4E8231C";
      if (STANDALONE_TEST_MODE) {
        accessGranted = true;
        updatePersonalWifi(true, String(DESK_ID) + "-B4E8231C", "12345678");
      }
      Serial.println("\n[SIMULASYON] Zeynep Kaya karti (B4E8231C) takildi.");
      processTelemetryAndSync();
      lastTelemetryTime = now;
    } else if (!SENSORS_CONNECTED && cmd == '0') {
      currentCardUid = "";
      accessGranted  = false;
      setServoLock(false);
      updatePersonalWifi(false, "", "");
      Serial.println("\n[SIMULASYON] Kart cikarildi.");
      processTelemetryAndSync();
      lastTelemetryTime = now;
    } else if (cmd == 'b' || cmd == 'B') {
      if (currentCardUid == "") {
        setServoLock(!isBreakLocked); // Sunucu bir sonraki telemetride doğru duruma getirir
      } else {
        Serial.println("[TEST] Cep icinde kart varken kilitlenmez.");
      }
    } else if (cmd == 's' || cmd == 'S') {
      processTelemetryAndSync();
      lastTelemetryTime = now;
    }
  }

  if (now - lastTelemetryTime >= TELEMETRY_INTERVAL) {
    processTelemetryAndSync();
    lastTelemetryTime = now;
  }
}