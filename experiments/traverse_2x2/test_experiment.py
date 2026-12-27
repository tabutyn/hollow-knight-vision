"""Offline checks only. No game, external data writes or candidate selection."""
import unittest
from common import CELLS, validate_splits, win, natural, STEPS
from learning import offers, pick, check_episodes, buffer, update
from policy import np, torch, actor, encode, MOTION, CURRENT, Split, CORE, new_model
from score import effects, paired_counts

class TestFactors(unittest.TestCase):
    def test_projection(self):
        x=np.arange(828,dtype='f')
        self.assertEqual(len(CORE),32)
        for c in CELLS:
            y=encode(x,c)
            self.assertTrue(np.array_equal(y,x[MOTION+CURRENT] if 'compact' in c else x))
            self.assertTrue(np.array_equal(encode(np.stack([x,x]),c)[1],y))
        self.assertIn(827,MOTION)
        self.assertNotIn(109,MOTION+CURRENT)
        self.assertIn(621+109,CURRENT)
    def test_no_future_or_cross_cell_input(self):
        for c in CELLS:
            p=new_model(c).policy
            self.assertEqual(isinstance(p.pi_features_extractor,Split),c.endswith('split'))
            self.assertEqual(p.observation_space.shape,(229 if 'compact' in c else 828,))
            if c.endswith('split'):
                self.assertIsNot(p.pi_features_extractor,p.vf_features_extractor)
                order=p.pi_features_extractor.order.tolist()
                self.assertEqual(sorted(order),list(range(len(order))))
    def test_protocol(self):
        seeds=set()
        for g in range(130):
            for o in offers(g):
                self.assertTrue(100000<=o['seed']<1000000-STEPS)
                self.assertFalse(seeds.intersection(range(o['seed'],o['seed']+STEPS)))
                seeds.update(range(o['seed'],o['seed']+STEPS))
        self.assertTrue(all(a['courses'][0]=='entrance-exit' for a in [offers(g)[0] for g in range(10)]))
    def test_receipt(self):
        s=dict(event='start',episode='x',seed=100,groundStart=None,startXY=[34.5,11.408],
               startHealth=5,crossing='entrance-exit')
        e=dict(event='end',seed=100,episode='x',noSave=True,invincible=False,scene='Town',
               gameState='PLAYING',heroAvailable=True,previousPlayable='Tutorial_01',health=2,reason='playable-town')
        self.assertTrue(win(e) and natural(s))
        check_episodes([s,e],'eval')
        for k,v in (('health',0),('heroAvailable',False),('invincible',True),('noSave',False),
                    ('gameState','ENTERING_LEVEL'),('episode','z'),('previousPlayable','Town')):
            with self.assertRaises(ValueError):check_episodes([s,dict(e,**{k:v})],'eval')
        with self.assertRaises(ValueError):check_episodes([dict(s,groundStart={'bodyClear': True}),e],'eval')
    def test_all_four_optimizers_and_behavior_checks(self):
        rng=np.random.default_rng(7901)
        for c in CELLS:
            m=new_model(c)
            self.assertFalse(m.policy.optimizer.state)
            net=actor(m.policy)
            initial=net[-1].weight.detach().clone()
            obs=encode(rng.uniform(-.8,.8,(256,828)).astype('f'),c).copy()
            with torch.no_grad():
                logits=net(torch.from_numpy(obs)).numpy()
            a,lp=zip(*(pick(z,rng) for z in logits))
            row=dict(x=obs,a=np.stack(a),lp=np.array(lp,dtype='f'),r=np.ones(256,dtype='f'),
                     done=np.zeros(256,bool),trunc=np.zeros(256,bool),boot=obs[:1],tail=obs[-1])
            row['trunc'][16]=True
            row['done'][88]=True
            with self.assertRaises(ValueError):buffer(m,[dict(row,lp=row['lp']+1)])
            with self.assertRaises(ValueError):buffer(m,[dict(row,boot=obs[:0])])
            b=buffer(m,[row,dict(row,r=row['r'].copy())])
            self.assertEqual(b.episode_starts[17,0],1)
            self.assertEqual(b.episode_starts[89,1],1)
            report=update(m,b,0)
            self.assertEqual(report['decisions'],512)
            self.assertFalse(torch.equal(net[-1].weight,initial))
    def test_manifest(self):
        train = dict(actorGeneration=10, sha256="a", file="train.npz")
        validation = dict(actorGeneration=11, sha256="b", file="validation.npz")
        validate_splits(dict(train=[train], validation=[validation]))
        for key in train:
            with self.subTest(key=key), self.assertRaises(ValueError):
                validate_splits(dict(train=[train], validation=[dict(validation, **{key: train[key]})]))

    def test_equal_scores_can_have_different_wins(self):
        def outcomes(bits):
            return [dict(seed=i,actorSeed=100+i,clear=bool(x)) for i,x in enumerate(bits)]
        a,b=outcomes([1,1,0,0]),outcomes([0,1,0,1])
        self.assertEqual(paired_counts(b,a),dict(both=1,lost=1,gained=1,neither=1))
        with self.assertRaises(AssertionError):
            paired_counts(b,a[::-1])

    def test_factor_effects_and_interaction(self):
        # Only the combination succeeds, always, on every matched seed.
        rows={k:[dict(clear=k=='compact_split') for _ in range(8)] for k in CELLS}
        e=effects(rows)
        self.assertEqual(e['compactMinusFull']['points'],50)
        self.assertEqual(e['splitMinusDense']['points'],50)
        self.assertEqual(e['interaction']['paired95'],[100,100])
        self.assertEqual(e['compactOnDense']['points'],0)
        self.assertEqual(e['splitOnCompact']['points'],100)

if __name__=='__main__':unittest.main(verbosity=2)
