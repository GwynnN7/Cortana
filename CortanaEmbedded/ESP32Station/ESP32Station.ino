#include <array>
#include <cmath>

#include <Adafruit_AHTX0.h>
#include <Adafruit_SHT4x.h>
#include <ArduinoJson.h>
#include <ArduinoOTA.h>
#include <BH1750.h>
#include <SparkFun_ENS160.h>
#include <WiFi.h>
#include <Wire.h>

constexpr char WIFI_SSID[] = "Cortana";
constexpr char WIFI_PASSWORD[] = "CortanaNetwork";
constexpr char CORTANA_IP[] = "10.42.0.1";
constexpr uint16_t CORTANA_PORT = 5116;

#ifndef CORTANA_OTA_PASSWORD
#error "CORTANA_OTA_PASSWORD is not defined (expected from .env via cortana flash)"
#endif
constexpr char OTA_PASSWORD[] = CORTANA_OTA_PASSWORD;

constexpr unsigned long WIFI_RETRY_INTERVAL = 15000;
constexpr unsigned long RECONNECT_INTERVAL = 1500;
constexpr unsigned long READING_INTERVAL = 5000;
constexpr unsigned long FACTS_INTERVAL = 300000;

struct Input {
  const char* channel;
  int pin;
  int indicatorPin;
};

struct I2CPins {
  int sda;
  int scl;
};

struct Readings {
  float temperature = 0;
  float humidity = 0;
  float airTemperature = 0;
  int light = 0;
  uint16_t co2 = 0;
  uint16_t tvoc = 0;
};

constexpr std::array<Input, 1> configuredInputs = {{
  {"motion", 23, 19},
}};

constexpr std::array<I2CPins, 3> i2cPinOptions = {{
  {21, 22},
  {13, 16},
  {13, 33},
}};

constexpr std::array<const char*, 6> i2cInputs = {{
  "light",
  "temperature",
  "humidity",
  "co2",
  "tvoc",
  "air_temperature",
}};

#ifndef CORTANA_SOURCE_ID
#define CORTANA_SOURCE_ID "station"
#endif

WiFiClient client;

Adafruit_AHTX0 aht;
Adafruit_SHT4x sht4;
BH1750 lightMeter;
SparkFun_ENS160 airQuality;

bool ahtReady = false;
bool ensReady = false;
bool lightReady = false;
bool sht4Ready = false;

bool hasAirTemperature = false;
bool hasAirQuality = false;
bool hasLight = false;
bool hasRoomClimate = false;
bool otaStarted = false;

Readings readings;
using InputStates = std::array<bool, configuredInputs.size()>;
InputStates lastSentInputs{};

unsigned long lastWifiAttempt = 0;
unsigned long lastConnect = 0;
unsigned long lastReading = 0;
unsigned long lastFacts = 0;

bool busResponds(int sda, int scl)
{
  Wire.end();
  if (!Wire.begin(sda, scl)) return false;

  for (uint8_t address = 1; address < 127; address++)
  {
    Wire.beginTransmission(address);
    if (Wire.endTransmission() == 0) return true;
  }

  return false;
}

void startI2C()
{
  for (const I2CPins& pins : i2cPinOptions)
    if (busResponds(pins.sda, pins.scl)) return;

  Wire.end();
  Wire.begin();
}

void initSensors()
{
  ahtReady = aht.begin(&Wire);

  ensReady = airQuality.begin();
  if (ensReady)
  {
    airQuality.setOperatingMode(SFE_ENS160_RESET);
    delay(100);
    airQuality.setOperatingMode(SFE_ENS160_STANDARD);
  }

  lightReady = lightMeter.begin(BH1750::CONTINUOUS_HIGH_RES_MODE, 0x23, &Wire);

  sht4Ready = sht4.begin(&Wire);
  if (sht4Ready)
  {
    sht4.setPrecision(SHT4X_HIGH_PRECISION);
    sht4.setHeater(SHT4X_NO_HEATER);
  }
}

void startOTA()
{
  ArduinoOTA.setHostname(CORTANA_SOURCE_ID);
  ArduinoOTA.setPassword(OTA_PASSWORD);
  ArduinoOTA.onStart([]() {
    client.stop();
  });
  ArduinoOTA.begin();
  otaStarted = true;
}

InputStates readInputs()
{
  InputStates states{};
  for (size_t i = 0; i < configuredInputs.size(); ++i)
  {
    const Input& input = configuredInputs[i];
    states[i] = digitalRead(input.pin) == HIGH;
    if (input.indicatorPin >= 0)
      digitalWrite(input.indicatorPin, states[i] ? HIGH : LOW);
  }
  return states;
}

void readSensors()
{
  if (ahtReady)
  {
    sensors_event_t airHumidity{};
    sensors_event_t airTemperature{};
    if (aht.getEvent(&airHumidity, &airTemperature) &&
        std::isfinite(airTemperature.temperature) &&
        std::isfinite(airHumidity.relative_humidity))
    {
      readings.airTemperature = airTemperature.temperature;
      hasAirTemperature = true;
      if (ensReady)
      {
        airQuality.setTempCompensationCelsius(airTemperature.temperature);
        airQuality.setRHCompensationFloat(airHumidity.relative_humidity);
      }
    }
  }

  if (ensReady && airQuality.checkDataStatus())
  {
    const uint8_t flags = airQuality.getFlags();
    const uint16_t eco2 = airQuality.getECO2();
    const uint16_t tvoc = airQuality.getTVOC();
    if (flags != 3 && eco2 > 0)
    {
      readings.co2 = eco2;
      readings.tvoc = tvoc;
      hasAirQuality = true;
    }
  }

  if (lightReady)
  {
    const float lux = lightMeter.readLightLevel();
    if (std::isfinite(lux) && lux >= 0.0f)
    {
      readings.light = static_cast<int>(lroundf(lux));
      hasLight = true;
    }
  }

  if (sht4Ready)
  {
    sensors_event_t roomHumidity{};
    sensors_event_t roomTemperature{};
    if (sht4.getEvent(&roomHumidity, &roomTemperature) &&
        std::isfinite(roomTemperature.temperature) &&
        std::isfinite(roomHumidity.relative_humidity))
    {
      readings.temperature = roomTemperature.temperature;
      readings.humidity = roomHumidity.relative_humidity;
      hasRoomClimate = true;
    }
  }
}

bool send(const JsonDocument& message)
{
  if (!client.connected()) return false;
  String payload;
  payload.reserve(256);
  serializeJson(message, payload);
  payload += '\n';

  const size_t written = client.write(
    reinterpret_cast<const uint8_t*>(payload.c_str()),
    payload.length());
  if (written != payload.length())
  {
    client.stop();
    return false;
  }
  return true;
}

bool announce()
{
  JsonDocument hello;
  hello["type"] = "hello";
  hello["magic"] = "cortana";
  hello["version"] = 1;
  hello["source"] = CORTANA_SOURCE_ID;
  hello["kind"] = "Station";
  hello["outputs"].to<JsonArray>();

  JsonArray inputs = hello["inputs"].to<JsonArray>();
  for (const Input& input : configuredInputs)
    inputs.add(input.channel);
  for (const char* channel : i2cInputs)
    inputs.add(channel);

  JsonObject facts = hello["facts"].to<JsonObject>();
  facts["name"] = CORTANA_SOURCE_ID;
  facts["os"] = "ESP32";
  return send(hello);
}

bool describe()
{
  const unsigned long seconds = millis() / 1000UL;
  char uptime[32];
  char signal[24];
  char memory[24];
  snprintf(uptime, sizeof(uptime), "%luh %lum", seconds / 3600UL, (seconds % 3600UL) / 60UL);
  snprintf(signal, sizeof(signal), "%d dBm", WiFi.RSSI());
  snprintf(memory, sizeof(memory), "%u KB free", (unsigned)(ESP.getFreeHeap() / 1024));

  JsonDocument report;
  report["type"] = "facts";
  JsonObject values = report["values"].to<JsonObject>();
  values["name"] = CORTANA_SOURCE_ID;
  values["os"] = "ESP32";
  values["uptime"] = uptime;
  values["ip"] = WiFi.localIP().toString();
  values["signal"] = signal;
  values["memory"] = memory;
  return send(report);
}

bool reportReadings(const InputStates& states)
{
  JsonDocument report;
  report["type"] = "reading";
  JsonObject values = report["values"].to<JsonObject>();
  for (size_t i = 0; i < configuredInputs.size(); ++i)
    values[configuredInputs[i].channel] = states[i] ? 1 : 0;

  if (hasLight) values["light"] = readings.light;
  if (hasRoomClimate)
  {
    values["temperature"] = readings.temperature;
    values["humidity"] = readings.humidity;
  }
  if (hasAirQuality)
  {
    values["co2"] = readings.co2;
    values["tvoc"] = readings.tvoc;
  }
  if (hasAirTemperature) values["air_temperature"] = readings.airTemperature;

  if (!send(report)) return false;
  lastSentInputs = states;
  return true;
}

void maintainWiFi(unsigned long now)
{
  if (WiFi.status() == WL_CONNECTED)
  {
    if (!otaStarted) startOTA();
    return;
  }

  if (client.connected()) client.stop();
  if (now - lastWifiAttempt >= WIFI_RETRY_INTERVAL)
  {
    lastWifiAttempt = now;
    WiFi.disconnect(false);
    WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  }
}

void setup()
{
  startI2C();

  for (const Input& input : configuredInputs)
  {
    pinMode(input.pin, INPUT);
    if (input.indicatorPin >= 0) pinMode(input.indicatorPin, OUTPUT);
  }

  initSensors();

  WiFi.mode(WIFI_STA);
  WiFi.setHostname(CORTANA_SOURCE_ID);
  WiFi.setAutoReconnect(true);
  WiFi.setSleep(false);
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  lastWifiAttempt = millis();
}

void loop()
{
  const unsigned long now = millis();
  maintainWiFi(now);
  if (otaStarted && WiFi.status() == WL_CONNECTED) ArduinoOTA.handle();

  const InputStates states = readInputs();

  const bool sampleDue = now - lastReading >= READING_INTERVAL;
  if (sampleDue)
  {
    lastReading = now;
    readSensors();
  }

  if (!client.connected())
  {
    if (WiFi.status() == WL_CONNECTED && now - lastConnect >= RECONNECT_INTERVAL)
    {
      lastConnect = now;
      client.stop();
      if (client.connect(CORTANA_IP, CORTANA_PORT, 1000))
      {
        client.setNoDelay(true);
        if (announce() && describe())
        {
          const unsigned long connectedAt = millis();
          lastFacts = connectedAt;
          if (!sampleDue)
          {
            lastReading = connectedAt;
            readSensors();
          }
          reportReadings(readInputs());
        }
      }
    }
    delay(20);
    return;
  }

  // This source has no outputs. Drain the Kernel's welcome frame.
  while (client.connected() && client.available() > 0) client.read();

  if (sampleDue || states != lastSentInputs) reportReadings(states);
  if (client.connected() && now - lastFacts >= FACTS_INTERVAL)
  {
    lastFacts = now;
    describe();
  }

  delay(20);
}
