#include <array>

#include <ArduinoJson.h>
#include <WiFi.h>
#include <driver/gpio.h>

constexpr char WIFI_SSID[] = "Cortana";
constexpr char WIFI_PASSWORD[] = "CortanaNetwork";
constexpr char CORTANA_IP[] = "10.42.0.1";
constexpr uint16_t CORTANA_PORT = 5116;
constexpr unsigned long INPUT_REPORT_INTERVAL = 5000;

struct Input {
  const char* channel;
  gpio_num_t pin;
};

constexpr std::array<Input, 2> configuredInputs = {{
  {"rca1", GPIO_NUM_12},
  {"rca2", GPIO_NUM_13},
}};

using InputStates = std::array<bool, configuredInputs.size()>;
InputStates lastSentInputs{};

struct Output {
  const char* channel;
  gpio_num_t pin;
  bool activeHigh;
};

constexpr std::array<Output, 4> configuredOutputs = {{
  {"relay1", GPIO_NUM_25, false},
  {"relay2", GPIO_NUM_26, false},
  {"relay3", GPIO_NUM_27, false},
  {"relay4", GPIO_NUM_33, false},
}};

enum class OutputState { Unknown, Off, On };
std::array<OutputState, configuredOutputs.size()> outputStates{};

#ifndef CORTANA_SOURCE_ID
#define CORTANA_SOURCE_ID "esp32-outputs"
#endif

WiFiClient client;
String frame;
bool discardFrame = false;
unsigned long lastConnect = 0;
unsigned long lastInputReport = 0;

bool writeOutput(size_t index, bool active)
{
  const Output& output = configuredOutputs[index];
  const bool written = gpio_set_level(output.pin, active == output.activeHigh ? 1 : 0) == ESP_OK;
  outputStates[index] = !written ? OutputState::Unknown : active ? OutputState::On : OutputState::Off;
  return written;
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
  JsonArray inputs = hello["inputs"].to<JsonArray>();
  for (const Input& input : configuredInputs) inputs.add(input.channel);
  hello["capabilities"].to<JsonArray>().add("OutputAcknowledgements");

  JsonArray outputs = hello["outputs"].to<JsonArray>();
  JsonObject states = hello["outputStates"].to<JsonObject>();
  for (size_t i = 0; i < configuredOutputs.size(); i++)
  {
    const char* channel = configuredOutputs[i].channel;
    outputs.add(channel);
    if (outputStates[i] != OutputState::Unknown) states[channel] = outputStates[i] == OutputState::On ? "On" : "Off";
  }
  send(hello);
}

InputStates readInputs()
{
  InputStates states{};
  for (size_t i = 0; i < configuredInputs.size(); i++)
    states[i] = digitalRead(configuredInputs[i].pin) == HIGH;
  return states;
}

void reportInputs(const InputStates& states)
{
  JsonDocument report;
  report["type"] = "reading";
  JsonObject values = report["values"].to<JsonObject>();
  for (size_t i = 0; i < configuredInputs.size(); i++)
    values[configuredInputs[i].channel] = states[i];
  send(report);
  lastSentInputs = states;
  lastInputReport = millis();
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

void setup()
{
  for (const Input& input : configuredInputs) pinMode(input.pin, INPUT_PULLDOWN);

  for (size_t i = 0; i < configuredOutputs.size(); i++)
  {
    writeOutput(i, false);
    if (gpio_set_direction(configuredOutputs[i].pin, GPIO_MODE_OUTPUT) != ESP_OK) outputStates[i] = OutputState::Unknown;
  }

  WiFi.mode(WIFI_STA);
  WiFi.setAutoReconnect(true);
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  frame.reserve(1024);
}

void loop()
{
  const unsigned long now = millis();
  if (!client.connected())
  {
    if (WiFi.status() == WL_CONNECTED && now - lastConnect >= 1500)
    {
      lastConnect = now;
      client.stop();
      frame = "";
      discardFrame = false;
      if (client.connect(CORTANA_IP, CORTANA_PORT, 1000))
      {
        announce();
        reportInputs(readInputs());
      }
    }
    delay(10);
    return;
  }

  while (client.available() > 0)
  {
    const char next = static_cast<char>(client.read());
    if (next == '\n')
    {
      if (!discardFrame && frame.length() > 0) handleCommand();
      frame = "";
      discardFrame = false;
    }
    else if (!discardFrame && frame.length() < 2048) frame += next;
    else discardFrame = true;
  }

  const InputStates states = readInputs();
  if (states != lastSentInputs || now - lastInputReport >= INPUT_REPORT_INTERVAL)
    reportInputs(states);
  delay(10);
}
