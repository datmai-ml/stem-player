"""BS-RoFormer, the network that separates the stems (inference only).

It cuts the spectrogram into frequency bands, then lets attention run along time and
across bands in turns, and finally predicts one spectrogram mask per stem.
Paper: https://arxiv.org/abs/2309.02612. Layer names match the public "BS-RoFormer SW"
weights, whose architecture follows https://github.com/lucidrains/BS-RoFormer (MIT).
"""
import torch
import torch.nn.functional as F
from torch import nn

STEMS = ["bass", "drums", "other", "vocals", "guitar", "piano"]  # the order it outputs
BANDS = [2] * 24 + [4] * 12 + [12] * 8 + [24] * 8 + [48] * 8 + [128, 129]
DIM, DEPTH, HEADS, HEAD_DIM = 256, 12, 8, 64
FFT, HOP = 2048, 512
CHUNK = 588800  # samples per window, about 13 seconds


class RMSNorm(nn.Module):
    def __init__(self, dim):
        super().__init__()
        self.gamma = nn.Parameter(torch.ones(dim))

    def forward(self, x):
        # In full precision: half precision can't hold the tiny floor that avoids 0 / 0.
        return F.normalize(x.float(), dim=-1) * x.shape[-1] ** 0.5 * self.gamma


class Rotary(nn.Module):
    """Encodes position by rotating pairs of values."""

    def __init__(self):
        super().__init__()
        self.freqs = nn.Parameter(torch.empty(HEAD_DIM // 2))

    def forward(self, x):
        angle = torch.arange(x.shape[-2], device=x.device)[:, None] * self.freqs
        cos, sin = angle.cos().to(x.dtype), angle.sin().to(x.dtype)
        a, b = x[..., 0::2], x[..., 1::2]
        return torch.stack((a * cos - b * sin, a * sin + b * cos), -1).flatten(-2)


class Attention(nn.Module):
    def __init__(self):
        super().__init__()
        self.rotary_embed = Rotary()
        self.norm = RMSNorm(DIM)
        self.to_qkv = nn.Linear(DIM, HEADS * HEAD_DIM * 3, bias=False)
        self.to_gates = nn.Linear(DIM, HEADS)
        self.to_out = nn.Sequential(nn.Linear(HEADS * HEAD_DIM, DIM, bias=False))

    def forward(self, x):
        x = self.norm(x)
        q, k, v = self.to_qkv(x).unflatten(-1, (3, HEADS, HEAD_DIM)).permute(2, 0, 3, 1, 4)
        out = F.scaled_dot_product_attention(self.rotary_embed(q), self.rotary_embed(k), v)
        out = out * self.to_gates(x).transpose(1, 2)[..., None].sigmoid()
        return self.to_out(out.transpose(1, 2).flatten(2))


class FeedForward(nn.Module):
    def __init__(self):
        super().__init__()
        self.net = nn.Sequential(RMSNorm(DIM), nn.Linear(DIM, DIM * 4), nn.GELU(),
                                 nn.Identity(), nn.Linear(DIM * 4, DIM))

    def forward(self, x):
        return self.net(x)


class Transformer(nn.Module):
    def __init__(self):
        super().__init__()
        self.layers = nn.ModuleList([nn.ModuleList([Attention(), FeedForward()])])

    def forward(self, x):
        for attention, feed_forward in self.layers:
            x = x + attention(x)
            x = x + feed_forward(x)
        return x


class BandSplit(nn.Module):
    def __init__(self, sizes):
        super().__init__()
        self.sizes = sizes
        self.to_features = nn.ModuleList(
            nn.Sequential(RMSNorm(size), nn.Linear(size, DIM)) for size in sizes)

    def forward(self, x):
        parts = x.split(self.sizes, -1)
        return torch.stack([layer(p) for layer, p in zip(self.to_features, parts)], -2)


class MaskEstimator(nn.Module):
    def __init__(self, sizes):
        super().__init__()
        self.to_freqs = nn.ModuleList(
            nn.Sequential(nn.Sequential(nn.Linear(DIM, DIM * 4), nn.Tanh(),
                                        nn.Linear(DIM * 4, size * 2)), nn.GLU(-1))
            for size in sizes)

    def forward(self, x):
        return torch.cat([layer(p) for layer, p in zip(self.to_freqs, x.unbind(-2))], -1)


class BSRoformer(nn.Module):
    def __init__(self):
        super().__init__()
        sizes = [band * 4 for band in BANDS]  # two channels, real and imaginary parts
        self.band_split = BandSplit(sizes)
        self.layers = nn.ModuleList(
            nn.ModuleList([Transformer(), Transformer()]) for _ in range(DEPTH))
        self.final_norm = RMSNorm(DIM)
        self.mask_estimators = nn.ModuleList(MaskEstimator(sizes) for _ in STEMS)
        self.register_buffer("window", torch.hann_window(FFT), persistent=False)

    def forward(self, audio):
        """(2, samples) in, (stems, 2, samples) out."""
        spec = torch.stft(audio, FFT, HOP, window=self.window, return_complex=True)
        # (channel, freq, time) -> (time, freq, channel, real/imaginary) -> flat per frame
        x = self.band_split(torch.view_as_real(spec).permute(2, 1, 0, 3).flatten(1))
        for along_time, across_bands in self.layers:
            x = along_time(x.transpose(0, 1)).transpose(0, 1)
            x = across_bands(x)
        x = self.final_norm(x)
        out = []
        for estimator in self.mask_estimators:
            mask = estimator(x).float().unflatten(-1, (-1, 2, 2)).permute(2, 1, 0, 3).contiguous()
            out.append(torch.istft(spec * torch.view_as_complex(mask), FFT, HOP,
                                   window=self.window, length=audio.shape[-1]))
        return torch.stack(out)


def load(path):
    model = BSRoformer()
    # weights_only: read numbers only, never run code stored in the file.
    model.load_state_dict(torch.load(path, map_location="cpu", weights_only=True))
    return model.eval()


@torch.inference_mode()
def separate(model, mix, device, progress=lambda done: None, overlap=2):
    """Splits a (2, samples) mix in overlapping windows that fade into each other."""
    model.to(device)
    step = CHUNK // overlap
    length = mix.shape[-1]
    # Pad so the start and end are covered by as many windows as the middle.
    padded = F.pad(mix, (CHUNK - step, CHUNK))
    fade = torch.hann_window(CHUNK + 2)[1:-1]
    total = torch.zeros(len(STEMS), 2, padded.shape[-1])
    weight = torch.zeros(padded.shape[-1])
    starts = range(0, length + CHUNK - step, step)
    for i, start in enumerate(starts):
        out = model(padded[:, start:start + CHUNK].to(device)).cpu()
        total[..., start:start + CHUNK] += out * fade
        weight[start:start + CHUNK] += fade
        progress((i + 1) / len(starts))
    span = slice(CHUNK - step, CHUNK - step + length)
    return dict(zip(STEMS, total[..., span] / weight[span]))
