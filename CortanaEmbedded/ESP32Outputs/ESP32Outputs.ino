#include <array>

#include <ArduinoJson.h>
#include <ArduinoOTA.h>
#include <WiFi.h>
#include <driver/gpio.h>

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
constexpr unsigned long PING_INTERVAL = 5000;

struct Output {
  const char* channel;
  gpio_num_t pin;
  bool activeHigh;
  bool pullDown = false;
};

constexpr std::array<Output, 6> configuredOutputs = {{
  {"relay1", GPIO_NUM_26, false},
  {"relay2", GPIO_NUM_25, false},
  {"relay3", GPIO_NUM_33, false},
  {"relay4", GPIO_NUM_32, false},
  {"rca1", GPIO_NUM_18, true, true},
  {"rca2", GPIO_NUM_19, true, true},
}};

enum class OutputState { Unknown, Off, On };
std::array<OutputState, configuredOutputs.size()> outputStates{};
std::array<bool, configuredOutputs.size()> outputReady{};

#ifndef CORTANA_SOURCE_ID
#define CORTANA_SOURCE_ID "outputs"
#endif

WiFiClient client;
String frame;
bool discardFrame = false;
bool otaStarted = false;
unsigned long lastWifiAttempt = 0;
unsigned long lastConnect = 0;
unsigned long lastPing = 0;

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

bool writeOutput(size_t index, bool active)
{
  if (!outputReady[index])
  {
    outputStates[index] = OutputState::Unknown;
    return false;
  }
  const Output& output = configuredOutputs[index];
  const bool written = gpio_set_level(output.pin, active == output.activeHigh ? 1 : 0) == ESP_OK;
  outputStates[index] = !written ? OutputState::Unknown : active ? OutputState::On : OutputState::Off;
  return written;
}

bool sendRaw(const char* data, size_t length)
{
  if (!client.connected()) return false;
  const size_t written = client.write(reinterpret_cast<const uint8_t*>(data), length);
  if (written != length)
  {
    client.stop();
    return false;
  }
  return true;
}

bool send(const JsonDocument& message)
{
  String payload;
  payload.reserve(256);
  serializeJson(message, payload);
  payload += '\n';
  return sendRaw(payload.c_str(), payload.length());
}

bool announce()
{
  JsonDocument hello;
  hello["type"] = "hello";
  hello["magic"] = "cortana";
  hello["version"] = 1;
  hello["source"] = CORTANA_SOURCE_ID;
  hello["kind"] = "Station";
  hello["inputs"].to<JsonArray>();
  hello["capabilities"].to<JsonArray>().add("OutputAcknowledgements");

  JsonArray outputs = hello["outputs"].to<JsonArray>();
  JsonObject states = hello["outputStates"].to<JsonObject>();
  for (size_t i = 0; i < configuredOutputs.size(); i++)
  {
    const char* channel = configuredOutputs[i].channel;
    outputs.add(channel);
    if (outputStates[i] != OutputState::Unknown)
      states[channel] = outputStates[i] == OutputState::On ? "On" : "Off";
  }
  return send(hello);
}

void handleCommand()
{
  JsonDocument command;
  if (deserializeJson(command, frame)) return;
  if (strcmp(command["type"] | "", "command") != 0 ||
      strcmp(command["id"] | "", CORTANA_SOURCE_ID) != 0) return;

  const char* channel = command["device"] | "";
  const char* error = "Unknown output";

  for (size_t i = 0; i < configuredOutputs.size(); i++)
  {
    if (strcmp(channel, configuredOutputs[i].channel) != 0) continue;

    const char* state = command["state"] | "";
    const bool on = strcmp(state, "On") == 0;
    error = (on || strcmp(state, "Off") == 0) && writeOutput(i, on) ? nullptr : "Could not set the output";
    break;
  }

  const char* request = command["requestId"] | "";
  if (request[0] == '\0') return;
  JsonDocument reply;
  reply["type"] = "output-result";
  reply["requestId"] = request;
  reply["ok"] = error == nullptr;
  if (error != nullptr) reply["error"] = error;
  send(reply);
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
  for (size_t i = 0; i < configuredOutputs.size(); i++)
  {
    const Output& output = configuredOutputs[i];
    const bool resetOk = gpio_reset_pin(output.pin) == ESP_OK;
    const bool pullOk = gpio_set_pull_mode(
      output.pin,
      output.pullDown ? GPIO_PULLDOWN_ONLY : GPIO_FLOATING) == ESP_OK;
    const bool levelOk = gpio_set_level(output.pin, output.activeHigh ? 0 : 1) == ESP_OK;
    const bool dirOk = gpio_set_direction(output.pin, GPIO_MODE_OUTPUT) == ESP_OK;

    outputReady[i] = resetOk && pullOk && levelOk && dirOk;
    outputStates[i] = outputReady[i] ? OutputState::Off : OutputState::Unknown;
  }

  WiFi.mode(WIFI_STA);
  WiFi.setHostname(CORTANA_SOURCE_ID);
  WiFi.setAutoReconnect(true);
  WiFi.setSleep(false);
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  lastWifiAttempt = millis();
  frame.reserve(1024);
}

void loop()
{
  const unsigned long now = millis();
  maintainWiFi(now);
  if (otaStarted && WiFi.status() == WL_CONNECTED) ArduinoOTA.handle();

  if (!client.connected())
  {
    if (WiFi.status() == WL_CONNECTED && now - lastConnect >= RECONNECT_INTERVAL)
    {
      lastConnect = now;
      client.stop();
      frame = "";
      discardFrame = false;
      if (client.connect(CORTANA_IP, CORTANA_PORT, 1000))
      {
        client.setNoDelay(true);
        if (announce()) lastPing = millis();
      }
    }
    delay(10);
    return;
  }

  while (client.connected() && client.available() > 0)
  {
    const char next = static_cast<char>(client.read());
    if (next == '\r') continue;
    if (next == '\n')
    {
      if (!discardFrame && frame.length() > 0) handleCommand();
      frame = "";
      discardFrame = false;
    }
    else if (!discardFrame && frame.length() < 2048) frame += next;
    else discardFrame = true;
  }

  if (client.connected() && now - lastPing >= PING_INTERVAL)
  {
    static constexpr char PING_FRAME[] = "{\"type\":\"ping\"}\n";
    sendRaw(PING_FRAME, sizeof(PING_FRAME) - 1);
    lastPing = now;
  }
  delay(10);
}
