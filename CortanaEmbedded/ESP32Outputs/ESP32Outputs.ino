#include <ArduinoJson.h>
#include <WiFi.h>
#include <driver/gpio.h>

constexpr char WIFI_SSID[] = "Cortana";
constexpr char WIFI_PASSWORD[] = "CortanaNetwork";
constexpr char CORTANA_IP[] = "10.42.0.1";
constexpr uint16_t CORTANA_PORT = 5116;

struct Output {
  const char* channel;
  gpio_num_t pin;
  bool activeHigh;
  unsigned int pulseMs;
};

constexpr std::array<Output, 4> configuredOutputs = {{
  {"relay1", GPIO_NUM_25, false, 0},
  {"relay2", GPIO_NUM_26, false, 0},
  {"relay3", GPIO_NUM_27, false, 0},
  {"relay4", GPIO_NUM_33, false, 0},
}};

#ifndef CORTANA_SOURCE_ID
#define CORTANA_SOURCE_ID "esp32-outputs"
#endif

WiFiClient client;
String frame;
bool discardFrame = false;
unsigned long lastConnect = 0;
unsigned long lastPing = 0;

bool writeOutput(const Output& output, bool active)
{
  return gpio_set_level(output.pin, active == output.activeHigh ? 1 : 0) == ESP_OK;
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
  hello["inputs"].to<JsonArray>();
  hello["capabilities"].to<JsonArray>().add("OutputAcknowledgements");

  JsonArray outputs = hello["outputs"].to<JsonArray>();
  JsonArray pulses = hello["pulseOutputs"].to<JsonArray>();
  JsonArray pulseOnly = hello["pulseOnlyOutputs"].to<JsonArray>();
  for (const Output& output : configuredOutputs)
  {
    outputs.add(output.channel);
    if (output.pulseMs > 0)
    {
      pulses.add(output.channel);
      pulseOnly.add(output.channel);
    }
  }
  send(hello);
}

void handleCommand()
{
  JsonDocument command;
  if (deserializeJson(command, frame)) return;
  if (strcmp(command["type"] | "", "command") != 0 ||
      strcmp(command["id"] | "", CORTANA_SOURCE_ID) != 0) return;

  const char* channel = command["device"] | "";
  const bool pulse = command["pulse"] | false;
  const char* error = "Unknown output";

  for (const Output& output : configuredOutputs)
  {
    if (strcmp(channel, output.channel) != 0) continue;

    if (pulse)
    {
      if (output.pulseMs == 0 || output.pulseMs > 1000)
      {
        error = "Pulse is unavailable on this output";
        break;
      }
      const bool raised = writeOutput(output, true);
      if (raised) delay(output.pulseMs);
      const bool released = writeOutput(output, false);
      error = !released ? "Could not release the output" : !raised ? "Could not activate the output" : nullptr;
    }
    else if (output.pulseMs > 0)
    {
      error = "This output only accepts pulses";
    }
    else
    {
      const char* state = command["state"] | "";
      const bool on = strcmp(state, "On") == 0;
      error = (on || strcmp(state, "Off") == 0) && writeOutput(output, on) ? nullptr : "Could not set the output";
    }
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
  for (const Output& output : configuredOutputs)
  {
    writeOutput(output, false);
    gpio_set_direction(output.pin, GPIO_MODE_OUTPUT);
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
        lastPing = now;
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

  if (now - lastPing >= 5000)
  {
    client.println(F("{\"type\":\"ping\"}"));
    lastPing = now;
  }
  delay(10);
}
