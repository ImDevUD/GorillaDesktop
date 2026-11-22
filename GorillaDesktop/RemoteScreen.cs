using System;
using UnityEngine;

namespace GorillaDesktop
{
    // Başka bir oyuncunun paylaştığı ekran: onun koyduğu yerde, aynı çerçeveyle. Sadece izlenir, tıklanamaz.
    // Ses ekrandan gelir ve uzaklaştıkça kısılır.
    internal sealed class RemoteScreen
    {
        public readonly StreamViewer Viewer;
        public readonly string UserId;

        private readonly GameObject root;
        private readonly Transform screen;
        private readonly Material material;
        private readonly TextMesh label;
        private readonly AudioSource audioSource;
        private readonly Func<Color, Material> makeMaterial;
        private readonly bool showLogo;
        private MonitorModel frame;
        private Texture2D texture;
        private byte[] pixels = new byte[0];
        private float aspect = 9f / 16f;

        public RemoteScreen(string userId, StreamViewer viewer, Func<Color, Material> makeMaterial, Font font, float volume, bool showLogo)
        {
            UserId = userId;
            Viewer = viewer;
            this.makeMaterial = makeMaterial;
            this.showLogo = showLogo;
            root = new GameObject("GorillaDesktop.Remote." + userId);
            UnityEngine.Object.DontDestroyOnLoad(root);

            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            UnityEngine.Object.Destroy(quad.GetComponent<Collider>());
            quad.name = "RemoteScreen";
            screen = quad.transform;
            screen.SetParent(root.transform, false);

            // Görüntü üstten alta geliyor: UV'leri dikeyde çevir
            var mesh = quad.GetComponent<MeshFilter>().mesh;
            var uvs = mesh.uv;
            for (var i = 0; i < uvs.Length; i++) uvs[i].y = 1f - uvs[i].y;
            mesh.uv = uvs;
            material = makeMaterial(new Color(0.03f, 0.03f, 0.04f));
            quad.GetComponent<Renderer>().material = material;

            // Üstte "X's screen" yazısı
            var labelObj = new GameObject("Label");
            labelObj.transform.SetParent(root.transform, false);
            label = labelObj.AddComponent<TextMesh>();
            label.font = font;
            label.fontSize = 64;
            label.characterSize = 0.004f;
            label.anchor = TextAnchor.LowerCenter;
            label.alignment = TextAlignment.Center;
            label.color = Color.white;
            labelObj.GetComponent<MeshRenderer>().material = font.material;

            var player = quad.AddComponent<AudioPlayer>();
            audioSource = player.Setup(volume, 12f);
            player.Source = viewer.Audio;
            audioSource.Play();

            RebuildFrame();
        }

        public void SetVolume(float volume) => audioSource.volume = Mathf.Clamp01(volume);

        public void Update(Vector3 position, Quaternion rotation, float width, float senderAspect, string owner)
        {
            // Yeni kare geldiyse dokuya yükle
            if (Viewer.TryGetFrame(ref pixels, out var w, out var h) && w > 0 && pixels.Length == w * h * 4)
            {
                if (texture == null || texture.width != w || texture.height != h)
                {
                    if (texture != null) UnityEngine.Object.Destroy(texture);
                    texture = new Texture2D(w, h, TextureFormat.BGRA32, false)
                    {
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp,
                    };
                    material.mainTexture = texture;
                    if (material.HasProperty("_BaseMap")) material.SetTexture("_BaseMap", texture);
                    SetColor(Color.white);
                }
                texture.LoadRawTextureData(pixels);
                texture.Apply(false);
            }

            // Çerçeve, gönderenin ekran oranıyla aynı olsun
            if (Mathf.Abs(senderAspect - aspect) > 0.001f)
            {
                aspect = senderAspect;
                RebuildFrame();
            }

            screen.SetPositionAndRotation(position, rotation);
            screen.localScale = new Vector3(width, width * aspect, 1f);
            frame.Follow(screen, width);
            var status = Viewer.Status;
            var text = owner + "'s screen" + (status == "Watching" ? "" : "  (" + status + ")");
            if (label.text != text) label.text = text;
            label.transform.SetPositionAndRotation(screen.TransformPoint(new Vector3(0f, 0.5f, 0f)) + screen.up * 0.04f, rotation);
        }

        public void Destroy()
        {
            // Bağlantı kapanırken oyun beklemesin
            var viewer = Viewer;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => viewer.Dispose());
            if (texture != null) UnityEngine.Object.Destroy(texture);
            frame?.Destroy();
            UnityEngine.Object.Destroy(root);
        }

        private void RebuildFrame()
        {
            frame?.Destroy();
            frame = new MonitorModel(root.transform, aspect, makeMaterial, showLogo);
        }

        private void SetColor(Color c)
        {
            material.color = c;
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", c);
        }
    }
}
