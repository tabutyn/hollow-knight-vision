"""The 2 x 2 factors. Encoding never reads a reward, seed, future frame or world coordinate."""
from common import SEED, STEPS
import numpy as np
import torch
from torch import nn
from torch.nn import functional as F
import gymnasium as gym
from stable_baselines3 import PPO
from stable_baselines3.common.torch_layers import BaseFeaturesExtractor
from stable_baselines3.common.logger import Logger
from hkv_bot_dataset import SCHEMAS, HISTORY_LENGTH, TRAVERSE_ACTION_SIZES as HEADS

torch.set_num_threads(1)
assert HISTORY_LENGTH==4 and len(SCHEMAS[17])==207 and tuple(HEADS)==(3,3,2,2,2,2,2,2,2)
CORE = ['knight_x','knight_y','room_changed','previous_horizontal','previous_aim',
        'previous_jump','previous_attack','blockade_dx','blockade_dy','blockade_direction',
        'health_fraction','road_distance','shared_path_present','shared_path_dx','shared_path_dy',
        'camera_vx','camera_vy'] + [f'enemy_{i}_{k}' for i in range(3) for k in ('x','y','width','height','present')]
MOTION = [t*207+SCHEMAS[17].index(name) for t in range(4) for name in CORE]
SCENE = [i for i in range(828) if i not in MOTION]
CURRENT = [3*207+i for i in range(104,205)]
assert len(MOTION)==128 and len(set(MOTION+CURRENT))==229
INDEX = np.array(MOTION+CURRENT)
def encode(raw,cell):
    if raw.shape[-1]!=828: raise ValueError('Expected four raw schema-17 frames')
    return raw[...,INDEX] if cell.startswith('compact_') else raw

class Split(BaseFeaturesExtractor):
    """Shared per-frame projection followed by ordered temporal fusion and a separate scene branch."""
    def __init__(self,observation_space):
        super().__init__(observation_space,features_dim=208)
        size=observation_space.shape[0]
        order=MOTION+SCENE if size==828 else list(range(229))
        self.register_buffer('order',torch.tensor(order),persistent=False)
        self.frame=nn.Sequential(nn.Linear(32,48),nn.Tanh())
        self.temporal=nn.Sequential(nn.Linear(192,48),nn.Tanh())
        self.scene=nn.Sequential(nn.Linear(size-128,160),nn.Tanh())
    def forward(self,x):
        z=x.index_select(1,self.order)
        m=self.frame(z[:,:128].reshape(-1,4,32)).flatten(1)
        return torch.cat((self.temporal(m),self.scene(z[:,128:])),dim=1)

class Space(gym.Env):
    def __init__(self,n):
        self.observation_space=gym.spaces.Box(-4,4,(n,),dtype=np.float32)
        self.action_space=gym.spaces.MultiDiscrete(HEADS)

def new_model(cell):
    n=229 if cell.startswith('compact_') else 828
    args=dict(net_arch=dict(pi=[160,160],vf=[160,160]))
    if cell.endswith('_split'):
        args=dict(net_arch=dict(pi=[160],vf=[160]),features_extractor_class=Split,share_features_extractor=False)
    model=PPO('MlpPolicy',Space(n),policy_kwargs=args,learning_rate=3.5e-5,
              ent_coef=.01,target_kl=.015,n_steps=STEPS,batch_size=256,n_epochs=3,device='cpu',seed=SEED)
    model.set_logger(Logger(None,[]))
    model._current_progress_remaining=1.
    return model

def actor(p):
    return nn.Sequential(p.pi_features_extractor,p.mlp_extractor.policy_net,p.action_net)

def save(model,cell,g,path):
    torch.save(dict(cell=cell,g=g,policy=model.policy.state_dict(),
                    optimizer=model.policy.optimizer.state_dict(),updates=model._n_updates,
                    steps=model.num_timesteps),path)
def load(path,cell,g):
    data=torch.load(path,map_location='cpu',weights_only=True)
    if (data['cell'],data['g'])!=(cell,g): raise ValueError('Wrong cell or generation')
    m=new_model(cell)
    m.policy.load_state_dict(data['policy'])
    m.policy.optimizer.load_state_dict(data['optimizer'])
    m._n_updates=data['updates']
    m.num_timesteps=data['steps']
    return m

def nll(logits,a):
    return sum(F.cross_entropy(part,a[:,i]) for i,part in enumerate(logits.split(HEADS,dim=1)))
