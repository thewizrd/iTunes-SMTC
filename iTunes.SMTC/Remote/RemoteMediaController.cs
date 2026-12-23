using iTunes.SMTC.Http;
using iTunes.SMTC.Remote.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace iTunes.SMTC.Remote
{
    [ApiController]
    [Route("am-remote/[action]")]
    [Route("remote/[action]")]
    public class RemoteMediaController : ControllerBase
    {
        private readonly RemoteSessionManager _sessionManager;

        public RemoteMediaController(RemoteSessionManager sessionManager)
        {
            _sessionManager = sessionManager;
        }

        [HttpGet]
        [ActionName("sessions")]
        public IActionResult GetSessions()
        {
            return Ok(_sessionManager.GetSessions());
        }

        [HttpPost]
        [ActionName("activeSession")]
        public IActionResult PostSetActiveSession([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] string sessionId)
        {
            if (_sessionManager.SetActiveSession(sessionId))
            {
                return Ok();
            }

            return NotFound();
        }

        [HttpGet]
        [ActionName("playerState")]
        public async Task<IActionResult> GetPlayerState(
            [FromQuery] bool includeArtwork = false,
            [FromQuery] string sessionId = null)
        {
            var state = await _sessionManager.GetPlayerStateAsync(includeArtwork, sessionId);
            return Ok(state);
        }

        [HttpGet]
        [ActionName("artwork")]
        public async Task<IActionResult> GetArtwork([FromQuery] string sessionId = null)
        {
            var artworkBytes = await _sessionManager.GetArtworkAsync(sessionId);
            return Ok(new { artwork = artworkBytes });
        }

        [HttpPost]
        [ActionName("command")]
        public IActionResult PostCommand(
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] string command,
            [FromQuery] string sessionId = null)
        {
            if (Enum.TryParse<RemoteControlCommand>(command, true, out var buttonCommand))
            {
                _sessionManager.SendCommand(buttonCommand, sessionId);
                return Ok();
            }

            return BadRequest();
        }

        [HttpPost]
        [ActionName("volume")]
        public IActionResult PostSetVolume([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] float volume)
        {
            if (volume >= 0 && volume <= 1)
            {
                _sessionManager.UpdateVolume(volume);
                return Ok();
            }

            return BadRequest();
        }

        [HttpPost]
        [ActionName("mute")]
        public IActionResult PostSetMute([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] bool mute)
        {
            _sessionManager.Mute(isMuted: mute);
            return Ok();
        }

        [HttpPost]
        [ActionName("playbackPosition")]
        public IActionResult PostSetPlaybackPosition(
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Disallow)] double timeInSeconds,
            [FromQuery] string sessionId = null)
        {
            if (double.IsFinite(timeInSeconds) && timeInSeconds >= 0)
            {
                _sessionManager.SetPlaybackPosition(timeInSeconds, sessionId);
                return Ok();
            }

            return BadRequest();
        }

        [HttpGet]
        [ActionName("ping")]
        public IActionResult GetPing()
        {
            return Ok();
        }

        [HttpGet]
        [ActionName("serverInfo")]
        public IActionResult GetServerInfo()
        {
            return Ok(new ServerInfo
            {
                MachineName = Environment.MachineName
            });
        }

        [HttpGet]
        [ActionName("subscribe")]
        [Produces("text/event-stream")]
        [ResponseCache(NoStore = true)]
        public IActionResult GetSubscription()
        {
            Response.StatusCode = 200;
            Response.Headers.CacheControl = "no-cache";
            Response.Headers.Connection = "keep-alive";
            Response.Headers.ContentType = "text/event-stream";

            return new PushStreamHttpResult(OnClientConnected, "text/event-stream");
        }

        private Task OnClientConnected(HttpContext context)
        {
            return Task.Factory.StartNew(() =>
            {
                var waitHndl = context.RequestAborted.WaitHandle;

                var client = TextWriter.Synchronized(new StreamWriter(context.Response.Body));
                _sessionManager.AddSseClient(context.TraceIdentifier, client);

                try
                {
                    waitHndl.WaitOne();
                }
                finally
                {
                    _sessionManager.RemoveSseClient(context.TraceIdentifier);
                }
            }, context.RequestAborted, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }
}
