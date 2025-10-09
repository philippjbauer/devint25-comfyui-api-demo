# ComfyUI Blazor Demo

A demonstration Blazor Server application that integrates with ComfyUI to generate images through a simple web interface. This project showcases real-time WebSocket communication, REST API integration, and dynamic UI updates in Blazor.

## 🎯 What This Demo Shows

-   **ComfyUI REST API Integration**: POST /prompt and GET /history endpoints
-   **WebSocket Real-Time Updates**: Live progress tracking during image generation
-   **Blazor Server Interactivity**: Event-driven UI updates with SignalR
-   **Image Generation Workflow**: Complete end-to-end image generation pipeline

## 📋 Prerequisites

Before running this demo, you need:

1. **ComfyUI Server Running**

    - ComfyUI must be running locally on `http://127.0.0.1:8188`
    - Install ComfyUI from: https://github.com/comfyanonymous/ComfyUI
    - Start ComfyUI before launching this demo

2. **.NET 9 SDK**

    - Download from: https://dotnet.microsoft.com/download/dotnet/9.0

3. **Workflow Template**
    - The `workflow.json` file must be in the project root directory (parent of ComfyBlazorDemo folder)
    - This file contains the ComfyUI workflow configuration that will be executed

## 🚀 Running the Demo

1. **Ensure ComfyUI is running:**

    ```bash
    # In your ComfyUI directory
    python main.py
    ```

    Verify it's accessible at http://127.0.0.1:8188

2. **Navigate to the project directory:**

    ```bash
    cd ComfyBlazorDemo
    ```

3. **Run the application:**

    ```bash
    dotnet run
    ```

4. **Open your browser:**

    - The application will start on `http://localhost:5000` (or another port shown in the console)
    - Navigate to the displayed URL

5. **Generate an image:**
    - Enter a text prompt (e.g., "a beautiful sunset over mountains")
    - Click "🎨 Generate Image"
    - Watch the real-time status updates
    - View the generated image once complete

## 📁 Project Structure

```
ComfyBlazorDemo/
├── Services/
│   └── ComfyApiService.cs       # Core ComfyUI API integration
├── Models/
│   └── ComfyModels.cs           # Data models for API communication
├── Components/
│   └── Pages/
│       └── Home.razor           # Main UI component
├── wwwroot/
│   └── app.css                  # Application styling
├── appsettings.json             # Configuration (ComfyUI URL)
└── Program.cs                   # Application startup
```

## 🔧 Configuration

The ComfyUI connection settings are in `appsettings.json`:

```json
{
    "ComfyUI": {
        "BaseUrl": "http://127.0.0.1:8188",
        "ClientId": "blazor-demo-client"
    }
}
```

**To change the ComfyUI server address:**

1. Edit `appsettings.json`
2. Update the `BaseUrl` to your ComfyUI instance
3. Restart the application

## 📚 Key Code Components

### ComfyApiService

The `ComfyApiService` class handles all ComfyUI communication:

-   **`SubmitPromptAsync()`**: Loads workflow.json, replaces prompt text and seed, submits to ComfyUI
-   **`ConnectWebSocketAsync()`**: Establishes WebSocket connection for real-time updates
-   **`GetHistoryAsync()`**: Retrieves execution history to find generated images
-   **`GetImageAsync()`**: Downloads the generated image bytes

**Important**: The service is registered with **Scoped** lifetime in `Program.cs`. This ensures the same service instance (and WebSocket connection) persists for the duration of the user's Blazor Server session. Using Transient lifetime would cause the WebSocket to close immediately after initialization.

### Event-Based Updates

The service uses events to notify the UI:

```csharp
public event Action<string>? OnStatusUpdate;    // Status messages
public event Action<int, int>? OnProgressUpdate; // Progress (current, max)
public event Action<string>? OnError;           // Error messages
```

The Blazor component subscribes to these events for real-time UI updates.

### Workflow Modification

The demo modifies the workflow.json template:

1. **Prompt Replacement**: Node 6 (CLIPTextEncode) - replaces with user input
2. **Seed Generation**: Node 3 (KSampler) - generates new random seed

## 🎓 Conference Demo Notes

This application is designed for **demonstration purposes**:

-   ✅ **Clear, well-documented code** for easy understanding
-   ✅ **Comprehensive XML comments** explaining ComfyUI integration
-   ✅ **Simple architecture** showing core concepts
-   ⚠️ **Not production-ready** (simplified error handling, no retry logic, etc.)

### What to Highlight During Demo

1. **Service Documentation**: Show the extensive XML comments in `ComfyApiService.cs`
2. **WebSocket Messages**: Explain the different message types (execution_start, progress, executed, etc.)
3. **Workflow Manipulation**: Show how we modify the JSON workflow template
4. **Real-Time Updates**: Demonstrate live status and progress updates
5. **Event-Driven Architecture**: Explain the event subscription pattern

## 🔍 ComfyUI API Endpoints Used

### POST /prompt

Submits a workflow for execution and returns a `prompt_id` for tracking.

**Request:**

```json
{
    "prompt": {
        /* workflow JSON */
    },
    "client_id": "blazor-demo-client"
}
```

**Response:**

```json
{
    "prompt_id": "uuid-string",
    "number": 1
}
```

### WebSocket /ws

Provides real-time execution updates:

-   `execution_start`: Workflow begins processing
-   `executing`: Current node being processed
-   `progress`: Progress within a node (e.g., 5/20 steps)
-   `executed`: Node completed with output
-   `execution_success`: All nodes completed successfully
-   `execution_error`: Error during execution

### GET /history/{prompt_id}

Returns execution history including output image filenames.

### GET /view

Downloads the generated image file.

## 🐛 Troubleshooting

**"Failed to connect to WebSocket"**

-   Ensure ComfyUI is running
-   Check that port 8188 is not blocked
-   Verify the BaseUrl in appsettings.json

**"WebSocket connection closes immediately" / "ComfyApiService disposed"**

-   This occurs if the service is registered with Transient lifetime
-   **Solution**: The service must be registered as **Scoped** using a factory pattern (see Program.cs)
-   **Do NOT use**: `AddHttpClient<ComfyApiService>()` - this registers as Transient
-   **Correct pattern**:
    ```csharp
    builder.Services.AddHttpClient();
    builder.Services.AddScoped<ComfyApiService>(serviceProvider => {
        var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient();
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var logger = serviceProvider.GetRequiredService<ILogger<ComfyApiService>>();
        return new ComfyApiService(httpClient, configuration, logger);
    });
    ```

**"Workflow file not found"**

-   Ensure `workflow.json` is in the correct location (parent directory)
-   Check the file path in the error message

**"No image in history"**

-   Wait for the execution to complete (watch status messages)
-   Check ComfyUI console for errors
-   Verify the workflow contains an output node (e.g., PreviewImage, SaveImage)

## 📖 Additional Resources

-   **ComfyUI Documentation**: https://docs.comfy.org/
-   **ComfyUI GitHub**: https://github.com/comfyanonymous/ComfyUI
-   **Blazor Documentation**: https://learn.microsoft.com/aspnet/core/blazor/

## 📝 License

This is a demo application for educational purposes. No license restrictions apply.
