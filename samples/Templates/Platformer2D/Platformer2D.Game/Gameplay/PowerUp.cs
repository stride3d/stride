using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Input;
using Stride.Engine;
using Stride.Physics;
using Stride.Core;
using Stride.Audio;
using Platformer2D.Player;

namespace Platformer2D.Gameplay;

public class PowerUp : AsyncScript
{
    public required StaticColliderComponent StaticColliderComponent { get; init; }
    
    [Display("Collect Coin")]
    public Sound? SoundEffect { get; set; }
    private SoundInstance? sfxInstance;

    public override async Task Execute()
    {
        while(Game.IsRunning)
        {
            // Waits for a Collision with the Character
            var collision = await StaticColliderComponent.NewCollision();
            var otherCollider = StaticColliderComponent == collision.ColliderA ? collision.ColliderB : collision.ColliderA;
            
            var player = otherCollider.Entity.Get<PlayerController>();
            if (player != null)
            {
                // Grant player power up
                player.CollectPowerUp();

                // Disable Sprite
                Entity.Get<SpriteComponent>().Enabled = false;
                sfxInstance = SoundEffect?.CreateInstance();
                sfxInstance?.Pitch = 1.5f;
                 
                // Play Sound
                sfxInstance?.Play();
                 
                // Disable Coin Object
                await Task.Delay(TimeSpan.FromSeconds(3));
                Entity.Scene = null;
            }
        }
    }
}
