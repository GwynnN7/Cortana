#include <array>

#include <Adafruit_AHTX0.h>
#include <Adafruit_SHT4x.h>
#include <ArduinoJson.h>
#include <BH1750.h>
#include <SparkFun_ENS160.h>
#include <WiFi.h>
#include <Wire.h>

constexpr char WIFI_SSID[] = "Cortana";
constexpr char WIFI_PASSWORD[] = "CortanaNetwork";
constexpr char CORTANA_IP[] = "10.42.0.1";
constexpr uint16_t CORTANA_PORT = 5116;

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

Readings readings;
using InputStates = std::array<bool, configuredInputs.size()>;
InputStates lastSentInputs{};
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
  sensors_event_t airHumidity, airTemperature;
  aht.getEvent(&airHumidity, &airTemperature);
  readings.airTemperature = airTemperature.temperature;
  airQuality.setTempCompensationCelsius(readings.airTemperature);
  airQuality.setRHCompensationFloat(airHumidity.relative_humidity);

  if (airQuality.checkDataStatus())
  {
    readings.co2 = airQuality.getECO2();
    readings.tvoc = airQuality.getTVOC();
  }

  readings.light = lightMeter.readLightLevel();

  sensors_event_t roomHumidity, roomTemperature;
  sht4.getEvent(&roomHumidity, &roomTemperature);
  readings.temperature = roomTemperature.temperature;
  readings.humidity = roomHumidity.relative_humidity;
}

void send(JsonDocument& message)
{
  serializeJson(message, client);
  client.println();
}

void announce()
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
  send(hello);
}

void describe()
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
  send(report);
}

void reportReadings(const InputStates& states)
{
  JsonDocument report;
  report["type"] = "reading";
  JsonObject values = report["values"].to<JsonObject>();
  for (size_t i = 0; i < configuredInputs.size(); ++i)
    values[configuredInputs[i].channel] = states[i] ? 1 : 0;
  values["light"] = readings.light;
  values["temperature"] = readings.temperature;
  values["humidity"] = readings.humidity;
  values["co2"] = readings.co2;
  values["tvoc"] = readings.tvoc;
  values["air_temperature"] = readings.airTemperature;
  send(report);
  lastSentInputs = states;
}

void setup()
{
  startI2C();

  for (const Input& input : configuredInputs)
  {
    pinMode(input.pin, INPUT);
    if (input.indicatorPin >= 0) pinMode(input.indicatorPin, OUTPUT);
  }

  aht.begin();
  airQuality.begin();
  airQuality.setOperatingMode(SFE_ENS160_STANDARD);
  lightMeter.begin();
  sht4.begin();
  sht4.setPrecision(SHT4X_HIGH_PRECISION);
  sht4.setHeater(SHT4X_NO_HEATER);

  WiFi.mode(WIFI_STA);
  WiFi.setAutoReconnect(true);
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  WiFi.setSleep(true);
}

void loop()
{
  const unsigned long now = millis();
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
        announce();
        describe();
        lastFacts = millis();
        if (!sampleDue)
        {
          lastReading = millis();
          readSensors();
        }
        reportReadings(states);
      }
    }
    delay(50);
    return;
  }

  // This source has no outputs. Drain the Kernel's welcome frame.
  while (client.available() > 0) client.read();

  if (sampleDue || states != lastSentInputs) reportReadings(states);
  if (now - lastFacts >= FACTS_INTERVAL)
  {
    lastFacts = now;
    describe();
  }

  delay(50);
}
